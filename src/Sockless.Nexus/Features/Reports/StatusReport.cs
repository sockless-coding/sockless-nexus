using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Reports;

/// <summary>Puts together what Nexus already stored. It contacts nothing, and every figure comes from here.</summary>
public sealed class StatusReport(NexusDbContext db, BackupReader backups)
{
    private const int MaxRows = 100;

    /// <summary>These have a section of their own.</summary>
    private static readonly AlertKind[] Apart = [AlertKind.NewDevice, AlertKind.NewPrivateDevice, AlertKind.MissingDevice, AlertKind.DeviceUpdate, AlertKind.OldBackup, AlertKind.EndOfSupport, AlertKind.Warranty];

    /// <summary>Everyone who reads reports may open what an Operator may.</summary>
    private static readonly ClaimsPrincipal Reader = new(new ClaimsIdentity([new(ClaimTypes.Role, nameof(Role.Operator))], "report"));

    /// <summary>The caller saves it.</summary>
    public async Task<Report> MakeAsync(DateTimeOffset from, DateTimeOffset to, DateTimeOffset now, string? by, CancellationToken ct)
    {
        var alerts = await db.Alerts.AsNoTracking().Where(a => a.OpenedAt != null).OrderBy(a => a.FirstSeen).ToListAsync(ct);
        var events = db.Events.AsNoTracking().Where(e => e.At >= from && e.At < to);
        var support = alerts.Where(a => a.Kind is AlertKind.EndOfSupport or AlertKind.Warranty).Select(Row).ToList();
        var problems = alerts.Where(a => !Apart.Contains(a.Kind)).Select(Row).ToList();
        var report = new Report
        {
            From = from, To = to, MadeAt = now, By = by,
            Sections =
            [
                Section("problems", "Problems", true, "Nexus knows of none.", problems),
                Section("missing", "Missing devices", true, "Every device that sources knew is still there.", await MissingAsync(ct)),
                await UpdatesAsync(now, ct),
                await BackupsAsync(alerts, ct),
                Section("support", "Support and warranties that end", true, "None that Nexus knows of.", support),
                await HappenedAsync("new", "New devices", "None were seen for the first time.", events.Where(e => e.Kind == EventKind.Found && e.DeviceId != null), ct),
                await HappenedAsync("gone", "Went missing or came back", "None did.", events.Where(e => e.Kind == EventKind.Missing || e.Kind == EventKind.Returned), ct),
                await HappenedAsync("changes", "Changes", "Nothing was changed through Nexus, and no configuration or published site changed.", events.Where(e => e.Kind == EventKind.Changed), ct),
                await HappenedAsync("alerts", "Problems that started or ended", "None did.", events.Where(e => e.Kind == EventKind.Problem || e.Kind == EventKind.Solved), ct),
                await HappenedAsync("other", "What else Nexus saw", "Nothing.", events.Where(e => e.Kind == EventKind.Software || e.Kind == EventKind.Renamed || e.Kind == EventKind.Moved || e.Kind == EventKind.Address || (e.Kind == EventKind.Found && e.DeviceId == null)), ct),
            ],
        };
        return report;
    }

    private static ReportRow Row(Alert alert) => new(alert.Title, alert.Message, alert.FirstSeen) { Link = alert.Link(Reader) };

    private static ReportSection Section(string id, string title, bool isNow, string empty, List<ReportRow> rows) => Section(id, title, isNow, empty, rows, rows.Count);

    /// <param name="count">Null when nobody can tell.</param>
    private static ReportSection Section(string id, string title, bool isNow, string empty, List<ReportRow> rows, int? count) =>
        new(id, title, isNow, count, Math.Max(0, rows.Count - MaxRows), empty, [.. rows.Take(MaxRows)]);

    private static async Task<ReportSection> HappenedAsync(string id, string title, string empty, IQueryable<HistoryEvent> events, CancellationToken ct)
    {
        var count = await events.CountAsync(ct);
        var rows = await events.OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(MaxRows).ToListAsync(ct);
        return new(id, title, false, count, count - rows.Count, empty, [.. rows.Select(e => e.Subject == "" ? new ReportRow(e.Text, "", e.At) : new ReportRow(e.Subject, e.Text, e.At) { DeviceId = e.DeviceId })]);
    }

    private async Task<List<ReportRow>> MissingAsync(CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).Where(d => d.Status == DeviceStatus.Missing && !d.IsTransient).ToListAsync(ct);
        var ids = devices.Select(d => d.Id).ToList();
        var seen = await db.Records.Where(r => r.DeviceId != null && ids.Contains(r.DeviceId.Value)).GroupBy(r => r.DeviceId!.Value).Select(g => new { g.Key, At = g.Max(r => r.LastSeenAt) }).ToDictionaryAsync(g => g.Key, g => g.At, ct);
        return [.. devices.Select(d => new ReportRow(d.Name, d.KindName, seen.TryGetValue(d.Id, out var at) ? at : null) { DeviceId = d.Id }).OrderByDescending(r => r.At)];
    }

    /// <summary>Of machines with an agent, and of devices whose source says it. One that can't be told is listed, and isn't counted.</summary>
    private async Task<ReportSection> UpdatesAsync(DateTimeOffset now, CancellationToken ct)
    {
        var waiting = await db.Software.Where(i => i.Available != null).GroupBy(i => i.SourceId).Select(g => new { g.Key, All = g.Count(), Security = g.Count(i => i.IsSecurity) }).ToDictionaryAsync(g => g.Key, ct);
        var machines = await db.Machines.AsNoTracking().Join(db.Sources.Where(s => s.Enabled), m => m.SourceId, s => s.Id, (m, s) => new { Machine = m, s.Name }).ToListAsync(ct);
        var devices = await db.ReadUpdatesAsync(now, ct);
        if (machines.Count + devices.Count == 0)
            return Section("updates", "Waiting updates", true, "Not known, because no agent and no source says anything about updates.", [], null);
        List<(int Count, bool IsKnown, ReportRow Row)> rows =
        [
            .. from m in machines
               let found = waiting.GetValueOrDefault(m.Machine.SourceId)
               where found is not null || m.Machine.RestartNeeded
               select (found?.All ?? 0, true, new ReportRow(m.Name, $"{(found is null ? "No updates" : Updates(found.All))}{(found?.Security > 0 ? $", {found.Security} for security" : "")}{(m.Machine.RestartNeeded ? ". It needs a restart" : "")}.", m.Machine.ReadAt) { Link = $"/software/machines/{m.Machine.SourceId}" }),
            .. from u in devices
               where !u.Facts.IsKnown || u.Facts.Waiting.Count > 0
               select (u.Facts.Waiting.Count, u.Facts.IsKnown, new ReportRow(u.Device.Name, u.Facts.IsKnown ? $"{Updates(u.Facts.Waiting.Count)}. To install on the device itself." : $"Not known. {u.Facts.Reason}".Trim(), u.ReadAt) { DeviceId = u.Device.Id }),
        ];
        return Section("updates", "Waiting updates", true, "None, on the machines with an agent and the devices whose source says so.",
            [.. rows.OrderByDescending(r => r.IsKnown).ThenByDescending(r => r.Count).ThenBy(r => Labels.SortKey(r.Row.Subject), StringComparer.Ordinal).Select(r => r.Row)], rows.Count(r => r.Count > 0));

        static string Updates(int count) => count == 1 ? "1 update" : $"{count} updates";
    }

    private async Task<ReportSection> BackupsAsync(List<Alert> alerts, CancellationToken ct)
    {
        var read = await backups.ReadAsync(ct);
        List<ReportRow> rows = [.. alerts.Where(a => a.Kind == AlertKind.OldBackup).Select(Row), .. read.Without.Select(d => new ReportRow(d.Name, "No Proxmox Backup Server that Nexus reads has a backup of it.", null) { DeviceId = d.Id })];
        var isKnown = read.Servers.Count > 0;
        return Section("backups", "Machines without a recent backup", true,
            isKnown ? "None, of the machines that Nexus can match with a backup." : "Not known, because Nexus reads no backup server.", rows, isKnown ? rows.Count : null);
    }
}
