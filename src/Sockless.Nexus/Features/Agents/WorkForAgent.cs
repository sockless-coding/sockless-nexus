using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Agents;

/// <summary>
/// Hands the worker of an agent what a person confirmed, and takes what became of it. Anonymous for sign-in: the credential of the
/// agent is checked here. It decides nothing itself, that is up to <see cref="SoftwareChanger"/>.
/// </summary>
public static class WorkForAgent
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost(AgentProtocol.WorkPath, AskAsync).AllowAnonymous().DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(AgentProtocol.MaxReportBytes));
        app.MapPost(AgentProtocol.ProgressPath, HearAsync).AllowAnonymous().DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(MaxProgressBytes));
    }

    private const int MaxProgressBytes = 256 * 1024;

    private static async Task<IResult> HearAsync(HttpContext context, NexusDbContext db, SoftwareChanger changer, IHubContext<SoftwareHub> pages, DatabaseStartup database, CancellationToken ct)
    {
        if (!database.IsReady)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (AgentRequest.CredentialHash(context) is not { } hash || await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.CredentialHash == hash, ct) is not { } agent)
            return Results.Unauthorized();
        if (await AgentRequest.ReadAsync(context, ProtocolJson.Default.WorkProgress, ct) is not { } said)
            return Results.BadRequest();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Changes, ct);
        if (!await changer.HearAsync(agent.SourceId, said.Id, [.. said.Lines.Take(WorkProgress.MaxLines).Select(AgentRequest.Clean).OfType<string>()], ct))
            return Results.NotFound();
        await transaction.CommitAsync(ct);
        await pages.TellAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> AskAsync(HttpContext context, NexusDbContext db, SoftwareChanger changer, IHubContext<SoftwareHub> pages, DatabaseStartup database, CancellationToken ct)
    {
        if (!database.IsReady)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (AgentRequest.CredentialHash(context) is not { } hash || !await db.Agents.AnyAsync(a => a.CredentialHash == hash, ct))
            return Results.Unauthorized();
        if (await AgentRequest.ReadAsync(context, ProtocolJson.Default.WorkRequest, ct) is not { } request)
            return Results.BadRequest();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (request.Software is not null)
            await db.LockAsync(NexusLock.Inventory, ct);
        if (await db.Agents.FirstOrDefaultAsync(a => a.CredentialHash == hash, ct) is not { } agent)
            return Results.Unauthorized(); // removed in the meantime
        if (request.Software is { } software)
            await SoftwareOfAgent.SaveAsync(db, agent.SourceId, software, request.SoftwareHash, ct);
        (agent.KnowsPower, agent.KnowsCheck) = (request.KnowsPower, request.KnowsCheck);
        var answer = await changer.NextAsync(agent, request.LocalTime, SoftwareOfAgent.Clean(request.Result), ct);
        await transaction.CommitAsync(ct);
        if (request.Result is not null || answer.Order is not null)
            await pages.TellAsync();
        return Results.Json(answer, ProtocolJson.Default.WorkResponse);
    }
}
