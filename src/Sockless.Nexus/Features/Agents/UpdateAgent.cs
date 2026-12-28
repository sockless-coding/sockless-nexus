using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Agents;

/// <summary>Gets the files of a release from GitHub.</summary>
public sealed class AgentDownloads(HttpClient http)
{
    public Task<HttpResponseMessage> GetAsync(string version, string file, CancellationToken ct) => http.GetAsync(AgentRelease.Address(version, file), HttpCompletionOption.ResponseHeadersRead, ct);
}

/// <summary>
/// Tells the updater of an agent which version to have, and passes on the files of that version when it can't reach GitHub. The
/// updater checks their signature, so Nexus can't make it install anything else. Anonymous for sign-in: the credential of the agent is checked here.
/// </summary>
public static class UpdateAgent
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost(AgentProtocol.UpdatePath, async (HttpContext context, NexusDbContext db, DatabaseStartup database, NexusVersion nexus, CancellationToken ct) =>
        {
            if (!database.IsReady)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (AgentRequest.CredentialHash(context) is not { } hash || await db.Agents.FirstOrDefaultAsync(a => a.CredentialHash == hash, ct) is not { } agent)
                return Results.Unauthorized();
            if (await AgentRequest.ReadAsync(context, ProtocolJson.Default.UpdateRequest, ct) is not { } request)
                return Results.BadRequest();
            (agent.UpdateAskedAt, agent.UpdateProblem) = (DateTimeOffset.UtcNow, AgentRequest.Clean(request.Problem));
            await db.SaveChangesAsync(ct);
            var wanted = agent.AutoUpdate && AgentRelease.ProgramFor(request.System) is not null && AgentRelease.IsNewer(nexus.Text, request.Version);
            return Results.Json(new UpdateResponse(wanted ? nexus.Text : null), ProtocolJson.Default.UpdateResponse);
        }).AllowAnonymous().DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(16 * 1024));

        app.MapGet(AgentProtocol.UpdatePath + "/{file}", async (string file, HttpContext context, NexusDbContext db, DatabaseStartup database, NexusVersion nexus, AgentDownloads downloads, CancellationToken ct) =>
        {
            if (!database.IsReady)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (AgentRequest.CredentialHash(context) is not { } hash || !await db.Agents.AnyAsync(a => a.CredentialHash == hash && a.AutoUpdate, ct))
                return Results.Unauthorized();
            // Only its own version, and only these files: this is not a way to the rest of the internet.
            if (!AgentRelease.IsReleased(nexus.Text) || !AgentRelease.IsFile(file))
                return Results.NotFound();
            try
            {
                var response = await downloads.GetAsync(nexus.Text, file, ct);
                context.Response.RegisterForDispose(response);
                return response.IsSuccessStatusCode ? Results.Stream(await response.Content.ReadAsStreamAsync(ct), MediaTypeNames.Application.Octet) : Results.StatusCode(StatusCodes.Status502BadGateway);
            }
            catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }
        }).AllowAnonymous();
    }
}
