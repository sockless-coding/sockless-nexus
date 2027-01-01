using System.Globalization;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Alerts;

/// <param name="Patience">How long it has to last before it is a problem.</param>
/// <param name="Stage">Higher when it is worse.</param>
public sealed record Problem(AlertKind Kind, object Subject, Guid SubjectId, string Title, string Message, TimeSpan Patience = default, int Stage = 0)
{
    public string Key => Alert.KeyFor(Kind, Subject);
}

/// <summary>Looks at everything that can give an alert. It only reads what is stored, and contacts nothing.</summary>
public sealed class FindProblems(NexusDbContext db, BackupReader backups)
{
    /// <summary>One failure is often only a restart.</summary>
    public const int MinFailures = 2;

    /// <summary>A lease that changes hands is briefly seen with two devices.</summary>
    public static readonly TimeSpan ConflictPatience = TimeSpan.FromMinutes(45);

    /// <summary>A lamp that somebody switched off at the wall is often back soon.</summary>
    public static readonly TimeSpan ZigbeePatience = TimeSpan.FromMinutes(30);

    /// <summary>Long enough to read the server a second time.</summary>
    public static readonly TimeSpan SensorPatience = TimeSpan.FromMinutes(20);

    /// <summary>Some lose the connection for a minute now and then. A short peak in the load is nothing either.</summary>
    public static readonly TimeSpan UpsConnectionPatience = TimeSpan.FromMinutes(10), OverloadPatience = TimeSpan.FromMinutes(2);

    /// <summary>For how many days a backup that got too old is worth a message, when Nexus doesn't know the machine.</summary>
    private const int UnknownShown = 14;

    private static readonly TimeSpan ChangeShown = TimeSpan.FromDays(7), Fresh = TimeSpan.FromMinutes(30), GoingOff = TimeSpan.FromMinutes(3);

    public async Task<List<Problem>> LookAsync(DateTimeOffset now, CancellationToken ct)
    {
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        var sources = await db.Sources.ToDictionaryAsync(s => s.Id, ct);
        return
        [
            .. await NewDevicesAsync(now, ct), .. await MissingDevicesAsync(ct), .. await SourcesAsync(sources, ct), .. Backups(sources), .. await AgentsAsync(now, ct),
            .. await ConflictsAsync(sources, now, ct), .. await ChangesAsync(now, ct), .. await WarrantiesAsync(now, ct), .. await SoftwareAsync(now, ct), .. await VulnerabilitiesAsync(ct), .. await EndOfSupportAsync(now, ct), .. await DeviceUpdatesAsync(now, ct), .. await StorageAsync(ct),
            .. await HomeAssistantAsync(ct), .. await ZigbeeAsync(ct), .. await UpsAsync(ct), .. (await BackupServersAsync(ct)).Select(p => p.Problem).OfType<Problem>(),
        ];
    }

    /// <summary>
    /// Whether something that isn't found any more got better. Otherwise it ended because of what a person did, or because time went
    /// by, and nobody needs a message about that.
    /// </summary>
    public async Task<bool> IsSolvedAsync(Alert alert, DateTimeOffset now, CancellationToken ct) => alert.Kind switch
    {
        AlertKind.MissingDevice => await db.Devices.AnyAsync(d => d.Id == alert.SubjectId && d.Status == DeviceStatus.Active, ct),
        AlertKind.Source or AlertKind.Identity => await db.Sources.AnyAsync(s => s.Id == alert.SubjectId && s.Enabled, ct),
        // It also isn't found any more when an Admin said that its silence is fine.
        AlertKind.Agent => (await db.ReadPresenceAsync(ct)).GetValueOrDefault(alert.SubjectId)?.At(now) == Silence.None,
        AlertKind.Backup => await db.Sources.AnyAsync(s => s.Id == alert.SubjectId && s.Enabled && s.BackupsEnabled && s.BackupFailures == 0, ct),
        AlertKind.Change => await db.Changes.AnyAsync(c => c.Id == alert.SubjectId && c.Outcome == ChangeOutcome.Applied, ct),
        AlertKind.AddressConflict => true,
        AlertKind.Vulnerability => await db.Machines.AnyAsync(m => m.SourceId == alert.SubjectId, ct) && !await db.Findings.AnyAsync(f => f.SourceId == alert.SubjectId && f.IsExploited && f.Fixed != null, ct),
        // It isn't found any more after an upgrade, or when its makers moved the date.
        AlertKind.EndOfSupport when alert.Key == Alert.KeyFor(alert.Kind, $"entered/{alert.SubjectId}") => await db.Devices.AnyAsync(d => d.Id == alert.SubjectId && d.SupportEndsOn != null && d.Status != DeviceStatus.Retired, ct),
        AlertKind.EndOfSupport => await db.Machines.AnyAsync(m => m.SourceId == alert.SubjectId, ct) || (await db.ReadUpdatesAsync(now, ct, alert.SubjectId)).Exists(u => u.Release is not null),
        // Only when its source still says so. One that got an agent, or whose source may not see updates any more, isn't solved.
        AlertKind.DeviceUpdate => (await db.ReadUpdatesAsync(now, ct, alert.SubjectId)).Exists(u => u.Facts.IsKnown),
        // Only when that very part is fine again. One that was taken out is not solved, and neither is one that nobody asks about any more.
        AlertKind.Storage => (await HardwareAsync(ct)).SelectMany(h => Parts(h.Device, h.Hardware, h.What, _ => false)).Any(p => p.Key == alert.Key && p.IsGood),
        // Only when Home Assistant still answers for itself, and knows about every update.
        AlertKind.HomeAssistant => (await HomeAssistantsAsync(ct)).Exists(x => alert.Key.StartsWith(Alert.KeyFor(alert.Kind, $"{x.Record}/"), StringComparison.Ordinal)),
        AlertKind.HomeAssistantUpdate => (await HomeAssistantsAsync(ct)).Exists(x => alert.Key == Alert.KeyFor(alert.Kind, x.Record) && x.Facts.Updates.TrueForAll(u => u.IsWaiting is not null)),
        // Only when Zigbee2MQTT still says something about it. One that was turned off there, or that nobody checks any more, isn't solved.
        AlertKind.ZigbeeOffline => (await ZigbeeDevicesAsync(ct)).Exists(x => alert.Key == Alert.KeyFor(alert.Kind, x.Record) && x.Facts is { IsDisabled: false, IsOnline: true })
            || (await ThreadDevicesAsync(ct)).Exists(x => alert.Key == Alert.KeyFor(alert.Kind, x.Record) && x.Facts.IsOnline == true),
        AlertKind.ZigbeeBattery => (await ZigbeeDevicesAsync(ct)).Exists(x => alert.Key == Alert.KeyFor(alert.Kind, x.Record) && x.Facts is { IsDisabled: false } facts && (facts.Battery is not null || facts.IsBatteryLow is not null)),
        // Only when the agent still sees it. One that was unplugged isn't solved.
        AlertKind.Ups => (await UpsesAsync(ct)).Exists(x => alert.Key.StartsWith(Alert.KeyFor(alert.Kind, $"{x.Record}/"), StringComparison.Ordinal)),
        // Only when that very part is fine again. A job, store or backup that was deleted isn't solved.
        AlertKind.BackupServer or AlertKind.OldBackup => (await BackupServersAsync(ct)).Exists(p => p.Key == alert.Key && p.IsGood),
        _ => false,
    };

    /// <summary>Everything about backups that can go wrong.</summary>
    private async Task<List<(string Key, bool IsGood, Problem? Problem)>> BackupServersAsync(CancellationToken ct)
    {
        var read = await backups.ReadAsync(ct);
        var known = await db.Alerts.Where(a => a.Kind == AlertKind.BackupServer).Select(a => a.Key).ToListAsync(ct);
        List<(string, bool, Problem?)> found = [];
        foreach (var server in read.Servers.Where(s => s is { Source.Enabled: true, Device: not null }))
        {
            var name = Name(server.Source.Name);
            if (server.Facts.ReadAt is not null)
                Add(AlertKind.BackupServer, $"{server.Record.Id}/read", server.Device!, !server.IsLate, server.IsLate, $"The backups on {name} can't be read", $"The agent last read them {Labels.Time(server.ReadAt)} UTC. Its page says why. Until then, nobody hears of a job that fails.", 1);
            foreach (var job in server.Facts.Jobs.Where(j => !j.IsDisabled))
                Add(AlertKind.BackupServer, $"{server.Record.Id}/job/{job.Key}", server.Device!, job.Result?.Health == Health.Good, job.Result?.IsProblem == true, $"The job {Name(job.Name)} on {name} {(job.Result?.Health == Health.Failed ? "failed" : "gave a warning")}",
                    $"{Name(job.What)}. It says: {Name(job.Result?.Text ?? "")}.{(job.LastRunAt is { } at ? $" It ran {Labels.Time(at)} UTC." : "")}", job.Result?.Health == Health.Failed ? 1 : 0);
            foreach (var store in server.Facts.Stores)
            {
                var (subject, space) = ($"{server.Record.Id}/store/{store.Key}", store.Space);
                Add(AlertKind.BackupServer, subject, server.Device!, space.State?.Health == Health.Good, space.State?.IsProblem == true, $"The store {Name(space.Name)} on {name} can't be used", $"It says: {Name(space.State?.Text ?? "")}. No backups can be made there, or put back.", 1);
                if (space.UsedPercent is not { } used)
                    continue;
                // Once there is an alert, it takes a bit more space to end it. Otherwise it would come and go around the limit.
                var isFull = used >= (known.Contains(Alert.KeyFor(AlertKind.BackupServer, subject + "/full")) ? StorageFact.NearlyFull - 2 : StorageFact.NearlyFull);
                Add(AlertKind.BackupServer, subject + "/full", server.Device!, !isFull, isFull, $"The store {Name(space.Name)} on {name} is nearly full", $"{used}% is used, and {Labels.Size(space.FreeBytes!.Value, isDisk: true)} is free. When it is full, no backups can be made.");
            }
        }

        var entries = read.Entries.Where(e => e is { IsUnread: false, Server: { Source.Enabled: true, Device: not null } }).ToList();
        foreach (var entry in entries)
            Add(AlertKind.BackupServer, $"{entry.Server.Record.Id}/item/{entry.Item.Key}", entry.Server.Device!, entry.Item.State?.IsProblem != true, entry.Item.State?.IsProblem == true, $"A backup of {Name(entry.Machine?.Name ?? entry.Item.Name)} on {Name(entry.Server.Source.Name)} is not good",
                $"{Name(entry.Item.State?.Text ?? "")}.", entry.Item.State?.Health == Health.Failed ? 1 : 0);

        // A machine can have backups in several places, and one of them may no longer be in use. So the newest of all counts.
        foreach (var machine in entries.Where(e => e.Machine?.Status == DeviceStatus.Active).GroupBy(e => e.Machine!.Id))
        {
            var newest = machine.OrderBy(e => e.IsOld(read.Days)).ThenByDescending(e => e.Item.LastAt).First();
            AddOld(newest, $"{machine.Key}", newest.Machine!, newest.IsOld(read.Days));
        }
        // Of the others nobody knows whether they still exist. One that was thrown away would give an alert forever, so that ends by itself.
        foreach (var entry in entries.Where(e => e.Machine is null))
            AddOld(entry, $"{entry.Server.Record.Id}/{entry.Item.Key}", entry.Server.Device!, entry.IsOld(read.Days) && !entry.IsOld(read.Days + UnknownShown));
        return found;

        void AddOld(BackupReader.Entry entry, string subject, Device about, bool isProblem) =>
            Add(AlertKind.OldBackup, subject, about, !entry.IsOld(read.Days), isProblem, $"There is no recent backup of {Name(entry.Machine?.Name ?? entry.Item.Name)}", $"{(entry.Item.LastAt is { } at ? $"The newest one on {Name(entry.Server.Source.Name)} is from {Labels.Time(at)} UTC." : $"{Name(entry.Server.Source.Name)} has none that is complete.")}");

        void Add(AlertKind kind, string subject, Device about, bool isGood, bool isProblem, string title, string message, int stage = 0)
        {
            var problem = new Problem(kind, subject, about.Id, title, message, Stage: stage);
            found.Add((problem.Key, isGood, isProblem ? problem : null));
        }
    }

    private async Task<List<(Guid Record, Device Device, UpsFact Facts)>> UpsesAsync(CancellationToken ct) =>
        [.. (await db.Records.AsNoTracking().Where(r => r.MissingSince == null && db.Sources.Any(s => s.Id == r.SourceId && s.Enabled && s.Kind == SourceKind.Agent))
            .Join(db.Devices.AsNoTracking().Where(d => d.Status != DeviceStatus.Retired), r => r.DeviceId, d => d.Id, (r, d) => new { Record = r, Device = d }).ToListAsync(ct))
            .Where(x => x.Record.Facts.Ups is not null).Select(x => (x.Record.Id, x.Device, x.Record.Facts.Ups!))];

    private async Task<List<Problem>> UpsAsync(CancellationToken ct)
    {
        List<Problem> found = [];
        var started = await db.BatteryRules.Where(r => r.ConfirmedAt != null && r.StartedAt != null).Select(r => r.DeviceId).ToListAsync(ct);
        foreach (var (record, device, ups) in await UpsesAsync(ct))
        {
            var isShuttingDown = started.Contains(device.Id);
            var name = Name(device.Name);
            if (ups.IsOnBattery)
                found.Add(Of("power", isShuttingDown ? $"The battery of {name} runs low, so machines shut down" : ups.IsBatteryLow ? $"The battery of {name} is nearly empty" : $"{name} runs on its battery",
                    $"It gets no power from the mains.{(ups.Charge is { } charge ? $" The battery is at {charge}%." : "")}{(ups.RuntimeSeconds is { } left ? $" By its own estimate it lasts {Labels.Lasts(left)}." : "")}", stage: isShuttingDown ? 2 : ups.IsBatteryLow ? 1 : 0));
            if (ups.NeedsBattery)
                found.Add(Of("battery", $"{name} needs a new battery", "It says so itself. Until then it may go off at once when the power fails.", SensorPatience));
            if (ups.IsOverloaded)
                found.Add(Of("load", $"{name} is overloaded", $"{(ups.Load is { } load ? $"Its load is {load}%. " : "")}Plug something into another outlet.", OverloadPatience));
            if (ups.Power == PowerFrom.Bypass)
                found.Add(Of("bypass", $"{name} is on bypass", "It passes the mains on, and its battery protects nothing.", SensorPatience));
            if (ups.Alarm is { } alarm && !ups.NeedsBattery && !ups.IsOverloaded && !ups.IsOnBattery)
                found.Add(Of("alarm", $"{name} gives an alarm", $"It says: {Name(alarm)}", OverloadPatience));
            if (ups.IsLost)
                found.Add(Of("connection", $"{name} can't be read", "The machine that it is connected to doesn't hear it any more. Look at its USB cable. What it said before is kept.", UpsConnectionPatience));

            Problem Of(string part, string title, string message, TimeSpan patience = default, int stage = 0) => new(AlertKind.Ups, $"{record}/{part}", device.Id, title, message, patience, stage);
        }
        return found;
    }

    private async Task<List<(Guid Record, Device Device, ZigbeeFact Facts)>> ZigbeeDevicesAsync(CancellationToken ct) =>
        [.. (await db.Records.AsNoTracking().Where(r => r.MissingSince == null && db.Sources.Any(s => s.Id == r.SourceId && s.Enabled && s.Kind == SourceKind.Zigbee2Mqtt))
            .Join(db.Devices.AsNoTracking().Where(d => d.Status != DeviceStatus.Retired), r => r.DeviceId, d => d.Id, (r, d) => new { Record = r, Device = d }).ToListAsync(ct))
            .Where(x => x.Record.Facts.Zigbee is not null).Select(x => (x.Record.Id, x.Device, x.Record.Facts.Zigbee!))];

    private async Task<List<(Guid Record, Device Device, ThreadFact Facts)>> ThreadDevicesAsync(CancellationToken ct) =>
        [.. (await db.Records.AsNoTracking().Where(r => r.MissingSince == null && db.Sources.Any(s => s.Id == r.SourceId && s.Enabled && s.Kind == SourceKind.HomeAssistant))
            .Join(db.Devices.AsNoTracking().Where(d => d.Status != DeviceStatus.Retired), r => r.DeviceId, d => d.Id, (r, d) => new { Record = r, Device = d }).ToListAsync(ct))
            .Where(x => x.Record.Facts.Thread is not null).Select(x => (x.Record.Id, x.Device, x.Record.Facts.Thread!))];

    private async Task<List<Problem>> ZigbeeAsync(CancellationToken ct)
    {
        var known = await db.Alerts.Where(a => a.Kind == AlertKind.ZigbeeBattery).Select(a => a.Key).ToListAsync(ct);
        List<Problem> found = [];
        foreach (var (record, device, facts) in await ZigbeeDevicesAsync(ct))
        {
            if (facts.IsOffline)
                found.Add(new(AlertKind.ZigbeeOffline, record, device.Id, $"{Name(device.Name)} is offline", $"Zigbee2MQTT doesn't hear it any more.{(facts.LastHeardAt is { } at ? $" The last time was {Labels.Time(at)} UTC." : "")}{(facts.Battery is { } left ? $" Its battery was at {left}%." : "")}", ZigbeePatience));
            // Once there is an alert, it takes a bit more to end it. A battery says something else when it gets warmer.
            if (facts.NeedsBattery(known.Contains(Alert.KeyFor(AlertKind.ZigbeeBattery, record)) ? ZigbeeFact.NearlyEmpty + 5 : ZigbeeFact.NearlyEmpty))
                found.Add(new(AlertKind.ZigbeeBattery, record, device.Id, $"The battery of {Name(device.Name)} is nearly empty", facts.Battery is { } percent ? $"It says {percent}%." : "It says that it is low."));
        }
        foreach (var (record, device, _) in (await ThreadDevicesAsync(ct)).Where(d => d.Facts.IsOnline == false))
            found.Add(new(AlertKind.ZigbeeOffline, record, device.Id, $"{Name(device.Name)} is offline", "Home Assistant doesn't reach it any more over Thread.", ZigbeePatience));
        return found;
    }

    private async Task<List<(Guid Record, Device Device, HomeAssistantFact Facts)>> HomeAssistantsAsync(CancellationToken ct) =>
        [.. (await db.Records.AsNoTracking().Where(r => r.MissingSince == null && db.Sources.Any(s => s.Id == r.SourceId && s.Enabled && s.Kind == SourceKind.HomeAssistant))
            .Join(db.Devices.AsNoTracking().Where(d => d.Status != DeviceStatus.Retired), r => r.DeviceId, d => d.Id, (r, d) => new { Record = r, Device = d }).ToListAsync(ct))
            .Where(x => x.Record.Facts.HomeAssistant is not null).Select(x => (x.Record.Id, x.Device, x.Record.Facts.HomeAssistant!))];

    /// <summary>One alert for each problem, and one for all updates of an instance: they come often, and are installed together.</summary>
    private async Task<List<Problem>> HomeAssistantAsync(CancellationToken ct)
    {
        List<Problem> found = [];
        foreach (var (record, device, facts) in await HomeAssistantsAsync(ct))
        {
            found.AddRange(facts.Issues.Where(i => i.Severity.IsProblem).Select(i => new Problem(AlertKind.HomeAssistant, $"{record}/{i.Key}", device.Id, $"Home Assistant on {Name(device.Name)}: {Name(i.Title)}",
                "Open Settings > System > Repairs in Home Assistant.", Stage: i.Severity.Health == Health.Failed ? 1 : 0)));
            var waiting = facts.Updates.Where(u => u is { IsWaiting: true, IsAutomatic: false }).ToList();
            if (waiting.Count > 0)
                found.Add(new(AlertKind.HomeAssistantUpdate, record, device.Id, $"Home Assistant on {Name(device.Name)} has updates waiting",
                    $"{string.Join(", ", waiting.Take(5).Select(u => $"{Name(u.Name)} {Name(u.Latest ?? "")}".TrimEnd()))}{(waiting.Count > 5 ? $" and {waiting.Count - 5} more" : "")}."));
        }
        return found;
    }

    private async Task<List<(Device Device, HardwareFact Hardware, string What)>> HardwareAsync(CancellationToken ct) =>
        [.. (await db.Records.AsNoTracking().Where(r => r.MissingSince == null && db.Sources.Any(s => s.Id == r.SourceId && s.Enabled && (s.Kind == SourceKind.Qnap || s.Kind == SourceKind.Redfish)))
            .Join(db.Devices.AsNoTracking().Where(d => d.Status != DeviceStatus.Retired), r => r.DeviceId, d => d.Id, (r, d) => new { Record = r, Device = d }).ToListAsync(ct))
            .Where(x => x.Record.Facts.Hardware is not null).Select(x => (x.Device, x.Record.Facts.Hardware!, x.Device.Kind == DeviceKind.Storage ? "NAS" : "server"))];

    private async Task<List<Problem>> StorageAsync(CancellationToken ct)
    {
        var known = await db.Alerts.Where(a => a.Kind == AlertKind.Storage).Select(a => a.Key).ToListAsync(ct);
        return [.. (await HardwareAsync(ct)).SelectMany(h => Parts(h.Device, h.Hardware, h.What, known.Contains)).Select(p => p.Problem).OfType<Problem>().DistinctBy(p => p.Key)];
    }

    /// <summary>Everything in a NAS or server that can break or fill up.</summary>
    /// <param name="what">The word for it, such as "NAS".</param>
    /// <param name="isKnown">Whether there is an alert with this key already.</param>
    private static IEnumerable<(string Key, bool IsGood, Problem? Problem)> Parts(Device device, HardwareFact hardware, string what, Func<string, bool> isKnown)
    {
        foreach (var disk in hardware.Disks)
            yield return State(disk.Name, disk.State, $"{(disk.Model is null ? "" : Name(disk.Model) + ". ")}Check your backup, and replace the disk if it goes on.");
        foreach (var part in hardware.Storage)
        {
            yield return State(part.Name, part.State, $"{(part.Detail is null ? "" : Name(part.Detail) + ". ")}Look at the {what} itself for the reason.");
            if (part is not { IsVolume: true, UsedPercent: { } used })
                continue;
            var subject = $"{device.Id}/{part.Name}/full";
            // Once there is an alert, it takes a bit more space to end it. Otherwise it would come and go around the limit.
            var isFull = used >= (isKnown(Alert.KeyFor(AlertKind.Storage, subject)) ? StorageFact.NearlyFull - 2 : StorageFact.NearlyFull);
            yield return Of(subject, !isFull, $"{part.Name} of {Name(device.Name)} is nearly full", $"{(part.Detail is null ? "" : Name(part.Detail) + ". ")}{used}% is used, and {Labels.Size(part.FreeBytes!.Value, isDisk: true)} is free.");
        }
        foreach (var part in hardware.Fans.Concat(hardware.PowerSupplies))
            yield return State(part.Name, part.State, $"Look at the {what} itself.");
        // A sensor doesn't fail: what it measures is wrong. A warning can come and go with the load.
        foreach (var sensor in hardware.Sensors)
            yield return Of($"{device.Id}/sensor/{sensor.Name}", sensor.State?.Health == Health.Good, $"{Name(sensor.Name)} of {Name(device.Name)} is {(sensor.State?.Health == Health.Failed ? "critical" : "outside its normal range")}",
                $"The {what} says: {Name(sensor.State?.Text ?? "")}{(sensor.Temperature is { } degrees ? $", at {degrees} °C" : sensor.Volts is { } volts ? string.Create(CultureInfo.InvariantCulture, $", at {volts:0.##} V") : "")}. Look at the {what} itself.",
                sensor.State?.IsProblem == true, sensor.State?.Health == Health.Failed ? 1 : 0, sensor.State?.Health == Health.Failed ? default : SensorPatience);

        (string, bool, Problem?) State(string part, StateFact? state, string advice) =>
            Of($"{device.Id}/{part}", state is { Health: Health.Good or Health.Busy }, $"{part} of {Name(device.Name)} {(state?.Health == Health.Failed ? "has failed or is failing" : "needs attention")}",
                $"The {what} says: {Name(state?.Text ?? "")}. {advice}", state?.IsProblem == true, state?.Health == Health.Failed ? 1 : 0);

        (string, bool, Problem?) Of(string subject, bool isGood, string title, string message, bool? isProblem = null, int stage = 0, TimeSpan patience = default)
        {
            var problem = new Problem(AlertKind.Storage, subject, device.Id, title, message, patience, stage);
            return (problem.Key, isGood, isProblem ?? !isGood ? problem : null);
        }
    }

    private async Task<List<Problem>> NewDevicesAsync(DateTimeOffset now, CancellationToken ct)
    {
        var devices = await db.Devices.Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().Where(Device.IsNew(now)).OrderBy(d => d.NewSince).ToListAsync(ct);
        return [.. devices.Select(d => new Problem(d.IsTransient ? AlertKind.NewPrivateDevice : AlertKind.NewDevice, d.Id, d.Id, $"New device: {Name(d.Name)}", $"{Describe(d)}First seen {Labels.Time(d.NewSince!.Value)} UTC."))];
    }

    private static string Describe(Device device)
    {
        var maker = device.Manufacturer ?? device.Interfaces.Select(i => Manufacturers.Find(i.Mac)).FirstOrDefault(m => m is not null);
        string?[] parts =
        [
            maker is null ? null : Name(maker), device.Interfaces.Select(i => i.Mac).FirstOrDefault(m => m is not null) is { } mac ? MacAddress.Format(mac) : null,
            device.Interfaces.SelectMany(i => i.Addresses).Select(a => a.Ip).OrderBy(Network.SortKey).FirstOrDefault()?.ToString(),
        ];
        return string.Join(", ", parts.OfType<string>()) is { Length: > 0 } text ? text + ". " : "";
    }

    private async Task<List<Problem>> MissingDevicesAsync(CancellationToken ct) =>
        [.. (await db.Devices.Include(d => d.Interfaces).Where(d => d.Status == DeviceStatus.Missing && !d.IsTransient).ToListAsync(ct))
            .Select(d => new Problem(AlertKind.MissingDevice, d.Id, d.Id, $"{Name(d.Name)} is missing", "No source sees it any more. Retire it if that is right."))];

    private async Task<List<Problem>> SourcesAsync(Dictionary<Guid, Source> sources, CancellationToken ct)
    {
        List<Problem> found = [];
        foreach (var source in sources.Values.Where(s => s is { Enabled: true, Kind: not SourceKind.Agent }))
            if (source.IsUntrusted)
                found.Add(new(AlertKind.Identity, source.Id, source.Id, $"{Name(source.Name)} has another certificate or host key",
                    "Nexus sent nothing to it. Find out why it changed: if you didn't do that, another system may be answering in its place."));
            else if (source.Failures >= MinFailures)
                found.Add(new(AlertKind.Source, source.Id, source.Id, $"{Name(source.Name)} can't be read",
                    (await db.Runs.Where(r => r.SourceId == source.Id).OrderByDescending(r => r.StartedAt).Select(r => r.Message).FirstOrDefaultAsync(ct) ?? "") + " What it said before is kept."));
        return found;
    }

    private static List<Problem> Backups(Dictionary<Guid, Source> sources) =>
        [.. sources.Values.Where(s => s is { Enabled: true, BackupsEnabled: true, BackupFailures: >= MinFailures }).Select(s => new Problem(AlertKind.Backup, s.Id, s.Id, $"The configuration of {Name(s.Name)} can't be backed up", $"{s.BackupProblem} The copies from before are kept."))];

    private async Task<List<Problem>> AgentsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var shutDown = await db.SoftwareJobs.Where(j => j.Action == WorkAction.ShutDown && j.State == JobState.Applied && j.SourceId != null).GroupBy(j => j.SourceId!.Value).Select(g => new { g.Key, At = g.Max(j => j.EndedAt) }).ToDictionaryAsync(j => j.Key, j => j.At, ct);
        // The patience is for after Nexus itself was off: then it heard nobody for a while.
        return [.. from x in (await db.ReadPresenceAsync(ct)).Values
                   let silence = x.At(now)
                   where silence is Silence.Unexpected or Silence.TooLong && !IsShutDown(x.Agent)
                   select new Problem(AlertKind.Agent, x.Source.Id, x.Source.Id, $"The agent on {Name(x.Source.Name)} is silent{(silence == Silence.TooLong ? " for longer than usual" : "")}",
                       $"Its last report came {Labels.Time(x.Agent.LastContactAt)} UTC. {(x.Device?.IsRunning == false ? "The host of this machine says that it is shut down." : "The machine may only be off.")}", Agent.Patience(x.Source))];

        // Somebody shut it down from here, and it wasn't heard since. It can still report while it goes off.
        bool IsShutDown(Agent agent) => shutDown.GetValueOrDefault(agent.SourceId) is { } at && agent.LastContactAt < at + GoingOff;
    }

    /// <summary>
    /// Two devices that were both seen with an address when their sources were last read. What is only reserved, leased or entered is
    /// no proof that a device uses it.
    /// </summary>
    private async Task<List<Problem>> ConflictsAsync(Dictionary<Guid, Source> sources, DateTimeOffset now, CancellationToken ct)
    {
        var devices = await db.Devices.Where(d => d.Status != DeviceStatus.Retired).ToDictionaryAsync(d => d.Id, ct);
        var networks = await db.Networks.Where(n => n.Prefix != null).ToListAsync(ct); // elsewhere, such as inside container hosts, everyone uses the same ones
        var used = new Dictionary<IPAddress, HashSet<Guid>>();
        foreach (var record in await db.Records.Where(r => r.MissingSince == null && r.DeviceId != null).ToListAsync(ct))
        {
            if (record.LastSeenAt < now - (2 * TimeSpan.FromMinutes(sources[record.SourceId].IntervalMinutes)) - Fresh || record.Facts.IsRunning == false || !devices.ContainsKey(record.DeviceId!.Value))
                continue;
            foreach (var item in record.Facts.Interfaces.Where(i => i.IsUp != false && (i.Mac is null || !MacAddress.IsShared(i.Mac))))
                foreach (var address in item.Addresses.Where(a => a.LastSeenAt is { } at ? at > record.LastSeenAt - Fresh : record.Facts.IsWhole && a.Assignment == Assignment.Static))
                    if (networks.Exists(n => n.Contains(address.Ip)))
                        (used.TryGetValue(address.Ip, out var by) ? by : used[address.Ip] = []).Add(record.DeviceId.Value);
        }

        return [.. from x in used where x.Value.Count > 1 let users = x.Value.Select(id => devices[id]).OrderBy(d => d.CreatedAt).ToList()
                   select new Problem(AlertKind.AddressConflict, x.Key, users[0].Id, $"{x.Key} is used by {users.Count} devices", $"{string.Join(" and ", users.Select(d => Name(d.Name)))}. Give one of them another address. If they are one device, merge them.", ConflictPatience)];
    }

    private async Task<List<Problem>> ChangesAsync(DateTimeOffset now, CancellationToken ct)
    {
        var since = now - ChangeShown;
        var known = await db.Alerts.Where(a => a.Kind == AlertKind.Change).Select(a => a.SubjectId).ToListAsync(ct);
        // One that failed is only worth a message when nobody knew that for a while. Otherwise it was on the screen of who made it.
        var changes = await db.Changes.Where(c => c.Outcome == ChangeOutcome.Unknown || (c.EndedAt > since && (c.Outcome == ChangeOutcome.Undone || (c.Outcome == ChangeOutcome.Failed && known.Contains(c.Id))))).ToListAsync(ct);
        // What became of an action is never known later, so that ends by itself.
        return [.. changes.Where(c => c.EndedAt > since || !c.Request.IsAction).Select(c => c.Outcome == ChangeOutcome.Unknown
            ? new Problem(AlertKind.Change, c.Id, c.Id, $"Nobody knows whether a change to {Name(c.DeviceName)} was made", $"{c.Summary}, by {c.By}. {c.Message}")
            : new Problem(AlertKind.Change, c.Id, c.Id, $"A change to {Name(c.DeviceName)} was {(c.Outcome == ChangeOutcome.Undone ? "undone" : "not made")}", $"{c.Summary}, by {c.By}. {c.Message}", Stage: 1))];
    }

    /// <summary>What a rule did, because nobody was watching, and whatever has no known outcome. Until the next one on that machine.</summary>
    private async Task<List<Problem>> SoftwareAsync(DateTimeOffset now, CancellationToken ct)
    {
        var since = now - ChangeShown;
        var jobs = await db.SoftwareJobs.Where(j => j.EndedAt > since && j.State != JobState.Cancelled && j.SourceId != null).ToListAsync(ct);
        return [.. jobs.GroupBy(j => j.SourceId).Select(g => g.MaxBy(j => j.EndedAt)!).Where(j => j.State == JobState.Unknown || ((j.RuleId ?? j.BatteryRuleId) is not null && j.State is JobState.Failed or JobState.Partial))
            .Select(j => new Problem(AlertKind.Software, j.Id, j.Id, $"{(SoftwareJob.IsPowerOff(j.Action) ? "Shutting down" : "Updating")} {Name(j.Machine)} went wrong", $"{j.PublicSummary}. {j.Message}"))];
    }

    private async Task<List<Problem>> VulnerabilitiesAsync(CancellationToken ct)
    {
        var found = (await db.Findings.Where(f => f.IsExploited && f.Fixed != null).ToListAsync(ct)).GroupBy(f => f.SourceId).ToList();
        var names = await db.Sources.Where(s => s.Kind == SourceKind.Agent).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        return [.. found.Select(g => new Problem(AlertKind.Vulnerability, g.Key, g.Key, $"{Name(names[g.Key])} has a vulnerability that is used in attacks",
            $"{string.Join(", ", g.Select(f => f.Cve).Distinct().Order(StringComparer.Ordinal).Take(5))}{(g.Count() > 5 ? " and more" : "")}. There is an update for it.", TimeSpan.FromMinutes(5)))];
    }

    private async Task<List<Problem>> EndOfSupportAsync(DateTimeOffset now, CancellationToken ct)
    {
        var states = await db.ReadReleasesAsync(now, ct);
        var names = await db.Sources.Where(s => s.Kind == SourceKind.Agent).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        // The same device can't be in both: one with an agent is left out of the second.
        var all = states.Select(s => (Subject: (object)s.Key, Id: s.Key, Name: names[s.Key], State: s.Value))
            .Concat((await db.ReadUpdatesAsync(now, ct)).Where(u => u.Release is not null).Select(u => (Subject: (object)$"device/{u.Device.Id}", u.Device.Id, u.Device.Name, State: u.Release!)));
        return [.. await EnteredEndsAsync(now, ct), .. all.Where(s => s.State.HasEnded || s.State.EndsSoon).Select(s => (s.Subject, s.Id, s.Name, s.State, On: s.State.Current.EndsOn!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
            .Select(x => new Problem(AlertKind.EndOfSupport, x.Subject, x.Id, $"The support of {x.State.Current.Label} on {Name(x.Name)} {(x.State.HasEnded ? "has ended" : "ends soon")}",
                $"{(x.State.HasEnded ? $"It got its last free security updates on {x.On}." : $"It gets security updates until {x.On}.")}{(x.State.Next is { } next ? $" {next.Label} is available." : "")}", Stage: x.State.HasEnded ? 1 : 0))];
    }

    /// <summary>The dates that a person entered, for what Nexus can't find out by itself.</summary>
    private async Task<List<Problem>> EnteredEndsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var until = today.AddDays(ReleaseState.NearDays);
        return [.. from device in await db.Devices.Where(d => d.SupportEndsOn <= until && d.Status != DeviceStatus.Retired).ToListAsync(ct)
                   let hasEnded = device.SupportEndsOn < today
                   let date = device.SupportEndsOn!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                   select new Problem(AlertKind.EndOfSupport, $"entered/{device.Id}", device.Id, $"The support of {Name(device.Name)} {(hasEnded ? "has ended" : "ends soon")}", $"The date that was entered for it is {date}.", Stage: hasEnded ? 1 : 0)];
    }

    /// <summary>One for each device, for all its updates together. Viewers see alerts too, so it doesn't name the packages.</summary>
    private async Task<List<Problem>> DeviceUpdatesAsync(DateTimeOffset now, CancellationToken ct)
    {
        var known = await db.Alerts.Where(a => a.Kind == AlertKind.DeviceUpdate).ToDictionaryAsync(a => a.SubjectId, ct);
        List<Problem> found = [];
        foreach (var (device, facts, _, _, _) in await db.ReadUpdatesAsync(now, ct))
            if (facts.Waiting.Count > 0)
                found.Add(new(AlertKind.DeviceUpdate, device.Id, device.Id, $"{Name(device.Name)} has updates waiting", $"{facts.Waiting.Count} in all. Nexus doesn't install {(facts.Waiting.Count == 1 ? "it" : "them")}: update the device itself."));
            else if (facts.Answer == UpdateAnswer.Failed && known.TryGetValue(device.Id, out var before))
                found.Add(new(AlertKind.DeviceUpdate, device.Id, device.Id, before.Title, before.Message)); // it couldn't be asked, so what was true still counts
        return found;
    }

    private async Task<List<Problem>> WarrantiesAsync(DateTimeOffset now, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var until = today.AddDays(await db.AlertSettings.Select(s => (int?)s.WarrantyDays).SingleOrDefaultAsync(ct) ?? AlertSettings.DefaultWarrantyDays);
        return [.. (await db.Devices.Where(d => d.WarrantyEndsOn >= today && d.WarrantyEndsOn <= until && d.Status != DeviceStatus.Retired).ToListAsync(ct))
            .Select(d => new Problem(AlertKind.Warranty, d.Id, d.Id, $"The warranty of {Name(d.Name)} ends", $"On {d.WarrantyEndsOn!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}."))];
    }

    /// <summary>Devices choose their own names, so a message never holds a long one, or one with more lines.</summary>
    private static string Name(string text)
    {
        text = string.Concat(text.Where(c => !char.IsControl(c)));
        return text.Length > 80 ? text[..79] + "…" : text;
    }
}
