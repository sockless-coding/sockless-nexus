using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>Brings together what backup servers have, and which machines that is about.</summary>
public sealed class BackupReader(NexusDbContext db)
{
    /// <param name="Device">Null while it waits in the review list.</param>
    public sealed record Server(Source Source, SourceRecord Record, Device? Device)
    {
        public BackupServerFact Facts => Record.Facts.BackupServer!;
        public DateTimeOffset ReadAt => Facts.ReadAt ?? Record.LastSeenAt;

        /// <summary>The agent reports, but couldn't read the backups for a while. It tries every half hour.</summary>
        public bool IsLate => Record.LastSeenAt - ReadAt > TimeSpan.FromHours(6);
    }

    /// <param name="Machine">The device that it is a backup of. Null when nobody can tell.</param>
    /// <param name="IsUnread">Its store can't be read now, so this is from before.</param>
    public sealed record Entry(Server Server, BackupItemFact Item, Device? Machine, bool IsUnread)
    {
        /// <summary>
        /// Counted until the server was last read, and not until now. Otherwise everything would be old when only the server is out of reach.
        /// </summary>
        public bool IsOld(int days) => Item.LastAt is null || Item.LastAt < Server.ReadAt.AddDays(-days);
    }

    /// <param name="Without">Machines in Proxmox VE of which no Proxmox Backup Server has a backup.</param>
    /// <param name="Unclear">How many machines have a number that occurs more than once, so that nobody can tell.</param>
    public sealed record Result(List<Server> Servers, List<Entry> Entries, List<Device> Without, int Unclear, int Days);

    public async Task<Result> ReadAsync(CancellationToken ct)
    {
        var days = await db.AlertSettings.Select(s => (int?)s.BackupDays).SingleOrDefaultAsync(ct) ?? AlertSettings.DefaultBackupDays;
        var records = await db.Records.AsNoTracking().Where(r => r.MissingSince == null).Join(db.Sources.AsNoTracking(), r => r.SourceId, s => s.Id, (r, s) => new { Record = r, Source = s })
            // An agent reads the Veeam on its own machine.
            .Where(x => x.Source.Kind == SourceKind.ProxmoxBackup || x.Source.Kind == SourceKind.Veeam || (x.Source.Kind == SourceKind.Agent && x.Record.Key == "host")).ToListAsync(ct);
        records.RemoveAll(r => r.Record.Facts.BackupServer is null);
        if (records.Count == 0)
            return new([], [], [], 0, days);

        var guests = (await db.Records.AsNoTracking().Where(r => r.MissingSince == null && r.DeviceId != null && db.Sources.Any(s => s.Id == r.SourceId && s.Kind == SourceKind.Proxmox)).Select(r => new { r.Key, r.DeviceId }).ToListAsync(ct))
            .Where(r => r.Key.StartsWith("qemu/", StringComparison.Ordinal) || r.Key.StartsWith("lxc/", StringComparison.Ordinal)).ToLookup(r => string.Join('/', r.Key.Split('/').Take(2)), r => r.DeviceId!.Value);
        var ids = guests.SelectMany(g => g).Concat(records.Select(r => r.Record.DeviceId).OfType<Guid>()).ToHashSet();
        var devices = await db.Devices.AsNoTracking().Where(d => ids.Contains(d.Id) && d.Status != DeviceStatus.Retired).ToDictionaryAsync(d => d.Id, ct);

        List<Server> servers = [.. records.Select(r => new Server(r.Source, r.Record, r.Record.DeviceId is { } id ? devices.GetValueOrDefault(id) : null)).OrderBy(s => s.Source.Name, StringComparer.CurrentCultureIgnoreCase)];
        List<Entry> entries = [];
        foreach (var server in servers)
        {
            var unread = server.Facts.Stores.Where(s => s.IsUnread).Select(s => s.Key).ToHashSet();
            entries.AddRange(server.Facts.Items.Select(i => new Entry(server, i, MachineOf(i), i.StoreKey is not null && unread.Contains(i.StoreKey))));
        }

        // Several clusters can use the same number. Then it says nothing.
        var unclear = guests.Where(g => g.Distinct().Count() > 1).ToList();
        var known = entries.Select(e => e.Machine?.Id).OfType<Guid>().Concat(unclear.SelectMany(g => g)).ToHashSet();
        List<Device> without = servers.Exists(s => s.Source.Kind == SourceKind.ProxmoxBackup)
            ? [.. guests.SelectMany(g => g).Distinct().Where(id => !known.Contains(id)).Select(devices.GetValueOrDefault).OfType<Device>().OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)] : [];
        return new(servers, entries, without, unclear.SelectMany(g => g).Distinct().Count(), days);

        // By its number only. A name never says which device something is.
        Device? MachineOf(BackupItemFact item) => item.Guest is { } guest && guests[guest].Distinct().ToList() is [var one] ? devices.GetValueOrDefault(one) : null;
    }
}
