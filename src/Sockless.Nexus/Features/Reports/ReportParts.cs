using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Reports;

/// <summary>What more than one kind of report has.</summary>
public static class ReportParts
{
    private const int MaxRows = 100;

    /// <summary>Everyone who reads reports may open what an Operator may.</summary>
    private static readonly ClaimsPrincipal Reader = new(new ClaimsIdentity([new(ClaimTypes.Role, nameof(Role.Operator))], "report"));

    public static ReportRow Row(Alert alert) => new(alert.Title, alert.Message, alert.FirstSeen) { Link = alert.Link(Reader) };
    public static ReportRow Row(HistoryEvent e) => e.Subject == "" ? new(e.Text, "", e.At) : new(e.Subject, e.Text, e.At) { DeviceId = e.DeviceId };

    public static ReportSection Now(string id, string title, string empty, List<ReportRow> rows) => Now(id, title, empty, rows, rows.Count);

    /// <param name="count">Null when nobody can tell.</param>
    public static ReportSection Now(string id, string title, string empty, List<ReportRow> rows, int? count, int most = MaxRows) =>
        new(id, title, true, count, Math.Max(0, rows.Count - most), empty, [.. rows.Take(most)]);

    /// <param name="newestFirst">Otherwise in the order in which it happened.</param>
    public static async Task<ReportSection> HappenedAsync(string id, string title, string empty, IQueryable<HistoryEvent> events, CancellationToken ct, bool newestFirst = true, int most = MaxRows)
    {
        var count = await events.CountAsync(ct);
        var rows = await (newestFirst ? events.OrderByDescending(e => e.At).ThenByDescending(e => e.Id) : events.OrderBy(e => e.At).ThenBy(e => e.Id)).Take(most).ToListAsync(ct);
        return new(id, title, false, count, count - rows.Count, empty, [.. rows.Select(Row)]);
    }

    public static async Task<ReportSection> BackupsAsync(BackupReader backups, IEnumerable<Alert> open, CancellationToken ct)
    {
        var read = await backups.ReadAsync(ct);
        List<ReportRow> rows = [.. open.Where(a => a.Kind == AlertKind.OldBackup).Select(Row), .. read.Without.Select(d => new ReportRow(d.Name, "No Proxmox Backup Server that Nexus reads has a backup of it.", null) { DeviceId = d.Id })];
        var isKnown = read.Servers.Count > 0;
        return Now("backups", "Machines without a recent backup",
            isKnown ? "None, of the machines that Nexus can match with a backup." : "Not known, because Nexus reads no backup server.", rows, isKnown ? rows.Count : null);
    }

    /// <summary>Such as "web-1, db-1 and 3 more".</summary>
    public static string Some(IEnumerable<string> names, int most)
    {
        var all = names.ToList();
        return string.Join(", ", all.Take(most)) + (all.Count > most ? $" and {all.Count - most} more" : "");
    }
}
