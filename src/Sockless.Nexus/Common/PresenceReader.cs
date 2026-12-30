using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>Loads what <see cref="AgentPresence"/> goes by.</summary>
public static class PresenceReader
{
    /// <returns>All agents, by source.</returns>
    public static async Task<Dictionary<Guid, AgentPresence>> ReadPresenceAsync(this NexusDbContext db, CancellationToken ct)
    {
        var sources = await db.Sources.AsNoTracking().Where(s => s.Kind == SourceKind.Agent).ToDictionaryAsync(s => s.Id, ct);
        var devices = (await db.Records.AsNoTracking().Where(r => r.Key == "host").Join(db.Devices.AsNoTracking(), r => r.DeviceId, d => (Guid?)d.Id, (r, d) => new { r.SourceId, Device = d }).ToListAsync(ct)).ToDictionary(x => x.SourceId, x => x.Device);
        var absences = (await db.AgentAbsences.AsNoTracking().ToListAsync(ct)).ToLookup(a => a.SourceId);
        return (await db.Agents.AsNoTracking().ToListAsync(ct)).Where(a => sources.ContainsKey(a.SourceId))
            .ToDictionary(a => a.SourceId, a => new AgentPresence(a, sources[a.SourceId], devices.GetValueOrDefault(a.SourceId), [.. absences[a.SourceId]]));
    }
}
