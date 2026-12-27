using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Agents;

/// <summary>Exchanges a token for a credential of its own. Anonymous on purpose: the token is what counts.</summary>
public static class EnrolAgent
{
    public static void Map(IEndpointRouteBuilder app) => app.MapPost(AgentProtocol.EnrolPath, async (HttpContext context, NexusDbContext db, DatabaseStartup database, CancellationToken ct) =>
    {
        if (!database.IsReady)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (await AgentRequest.ReadAsync(context, ProtocolJson.Default.EnrolRequest, ct) is not { Token.Length: > 0 and <= 200 } request)
            return Results.BadRequest();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Deleting it is what makes it work once, also for two at the same moment.
        var (hash, now) = (AgentSecret.Hash(request.Token), DateTimeOffset.UtcNow);
        if (await db.Invitations.Where(i => i.TokenHash == hash && i.ExpiresAt > now).ExecuteDeleteAsync(ct) != 1)
            return Results.Unauthorized();

        var credential = AgentSecret.Create();
        var source = new Source { Name = AgentRequest.Clean(request.HostName) ?? "Unnamed", Kind = SourceKind.Agent, Enabled = true };
        var agent = new Agent { SourceId = source.Id, LastContactAt = now, CredentialHash = AgentSecret.Hash(credential), Version = AgentRequest.Clean(request.Version) ?? "", System = AgentRequest.Clean(request.System) ?? "" };
        db.Sources.Add(source);
        db.Agents.Add(agent);
        db.Audit.Add(AuditEntry.For("agent", "agent.enrolled", source.Name, null, new { source.Name, agent.System, agent.Version }));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Results.Json(new EnrolResponse(credential), ProtocolJson.Default.EnrolResponse);
    }).AllowAnonymous().DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(16 * 1024));
}
