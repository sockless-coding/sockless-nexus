using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Agents;

/// <summary>
/// Hands the worker of an agent what a person confirmed, and takes what became of it. Anonymous for sign-in: the credential of the
/// agent is checked here. It decides nothing itself, that is up to <see cref="SoftwareChanger"/>.
/// </summary>
public static class WorkForAgent
{
    public static void Map(IEndpointRouteBuilder app) => app.MapPost(AgentProtocol.WorkPath, async (HttpContext context, NexusDbContext db, SoftwareChanger changer, DatabaseStartup database, CancellationToken ct) =>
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
        var answer = await changer.NextAsync(agent, request.LocalTime, SoftwareOfAgent.Clean(request.Result), ct);
        await transaction.CommitAsync(ct);
        return Results.Json(answer, ProtocolJson.Default.WorkResponse);
    }).AllowAnonymous().DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(AgentProtocol.MaxReportBytes));
}
