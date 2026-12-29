using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>Loads what <see cref="SystemReleases"/> compares.</summary>
public static class ReleaseReader
{
    /// <returns>By source. Without machines that nothing is known about.</returns>
    public static async Task<Dictionary<Guid, ReleaseState>> ReadReleasesAsync(this NexusDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var releases = await db.SystemReleases.AsNoTracking().ToListAsync(ct);
        if (releases.Count == 0)
            return [];
        var makers = (await db.Software.AsNoTracking().Where(i => SystemReleases.Makers.Contains(i.ItemId) && i.Version != null).ToListAsync(ct)).ToLookup(i => i.SourceId);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        return (await db.Machines.AsNoTracking().ToListAsync(ct))
            .Select(m => (m.SourceId, State: SystemReleases.Of(m, makers[m.SourceId].DistinctBy(i => i.ItemId).ToDictionary(i => i.ItemId, i => i.Version!), releases, today)))
            .Where(x => x.State is not null).ToDictionary(x => x.SourceId, x => x.State!);
    }
}
