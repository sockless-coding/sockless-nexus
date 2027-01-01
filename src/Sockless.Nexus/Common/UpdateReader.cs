using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>What sources say about the updates of devices that have no agent.</summary>
public static class UpdateReader
{
    private static readonly SourceKind[] Tellers = [SourceKind.Proxmox, SourceKind.ProxmoxBackup, SourceKind.UniFi, SourceKind.PfSense];

    /// <param name="By">The source that said it.</param>
    /// <param name="ReadAt">When it said so. The device itself can have looked for updates before that.</param>
    /// <param name="Release">Where its system stands. Null when Nexus doesn't know that.</param>
    public sealed record Entry(Device Device, UpdatesFact Facts, Source By, DateTimeOffset ReadAt, ReleaseState? Release);

    /// <summary>One for each device. Without those whose agent lists their software: it knows more, and nothing may count twice.</summary>
    /// <param name="only">Only this device.</param>
    public static async Task<List<Entry>> ReadUpdatesAsync(this NexusDbContext db, DateTimeOffset now, CancellationToken ct, Guid? only = null)
    {
        var rows = (await db.Records.AsNoTracking().Where(r => r.MissingSince == null && (only == null || r.DeviceId == only)
                && !db.Records.Any(a => a.DeviceId == r.DeviceId && a.Key == "host" && a.MissingSince == null && db.Machines.Any(m => m.SourceId == a.SourceId) && db.Sources.Any(s => s.Id == a.SourceId && s.Enabled)))
            .Join(db.Sources.AsNoTracking().Where(s => s.Enabled && Tellers.Contains(s.Kind)), r => r.SourceId, s => s.Id, (r, s) => new { Record = r, Source = s })
            .Join(db.Devices.AsNoTracking().Where(d => d.Status != DeviceStatus.Retired), x => x.Record.DeviceId, d => d.Id, (x, d) => new { x.Record, x.Source, Device = d }).ToListAsync(ct))
            .Where(x => x.Record.Facts.Updates is not null).ToList();
        if (rows.Count == 0)
            return [];
        var releases = await db.SystemReleases.AsNoTracking().ToListAsync(ct);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        List<Entry> found = [];
        foreach (var device in rows.GroupBy(r => r.Device.Id))
        {
            // Proxmox VE and Backup Server on one machine both list all of its packages. Who knows something counts before who doesn't.
            var said = device.OrderBy(r => r.Record.Facts.Updates!.Answer).ThenByDescending(r => r.Record.LastSeenAt).ToList();
            var first = said[0];
            var facts = first.Record.Facts.Updates!;
            if (facts.IsKnown)
                facts = facts with { Waiting = [.. said.Where(r => r.Record.Facts.Updates!.IsKnown).SelectMany(r => r.Record.Facts.Updates!.Waiting).DistinctBy(u => u.Name).OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)] };
            // As with an agent, Proxmox VE decides when both are on it.
            var system = said.Select(r => r.Record.Facts.System).OfType<SystemFact>().OrderBy(s => s.System != SystemRelease.Proxmox).FirstOrDefault();
            found.Add(new(first.Device, facts, first.Source, first.Record.LastSeenAt, system is null ? null : SystemReleases.Of(system.System, system.Release, releases, today)));
        }
        return found;
    }
}
