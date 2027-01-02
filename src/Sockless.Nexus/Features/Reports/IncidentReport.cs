using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using static Sockless.Nexus.Features.Reports.ReportParts;

namespace Sockless.Nexus.Features.Reports;

/// <summary>What happened in a short time, in order, with what was changed shortly before. It says nothing about the cause.</summary>
public sealed class IncidentReport(NexusDbContext db)
{
    public static readonly TimeSpan Longest = TimeSpan.FromDays(7);
    private static readonly TimeSpan Before = TimeSpan.FromDays(1);
    private const int MaxRows = 500;

    private static readonly EventKind[] Causes = [EventKind.Changed, EventKind.Software, EventKind.Moved, EventKind.Address, EventKind.Renamed, EventKind.Found];

    /// <summary>The caller saves it.</summary>
    public async Task<Report> MakeAsync(DateTimeOffset from, DateTimeOffset to, DateTimeOffset now, string? by, CancellationToken ct)
    {
        var start = from - Before;
        var events = db.Events.AsNoTracking().Where(e => e.At >= from && e.At < to);
        var open = await db.Alerts.AsNoTracking().Where(a => a.OpenedAt != null && a.FirstSeen < to).OrderBy(a => a.FirstSeen).ToListAsync(ct);
        var gone = await events.Where(e => e.Kind == EventKind.Missing && e.DeviceId != null && db.Devices.Any(d => d.Id == e.DeviceId && d.Status == DeviceStatus.Missing)).OrderBy(e => e.At).ToListAsync(ct);
        return new()
        {
            Kind = ReportKind.Incident, From = from, To = to, MadeAt = now, By = by,
            Sections =
            [
                await HappenedAsync("before", "Changed in the 24 hours before", "Nothing that Nexus saw.", db.Events.AsNoTracking().Where(e => e.At >= start && e.At < from && Causes.Contains(e.Kind)), ct),
                await HappenedAsync("timeline", "What happened, in order", "Nexus saw nothing happen.", events, ct, newestFirst: false, MaxRows) with
                    { Note = "The times are when Nexus noticed. Most sources are only read every few minutes, and a problem has to last a while before it counts, so something may have happened earlier, and in another order." },
                Now("gone", "Went missing in it, and still is", "Nothing is.", [.. gone.DistinctBy(e => e.DeviceId).Select(Row)]),
                Now("open", "Problems that began before the end of it, and still go on", "None do.", [.. open.Select(Row)]),
            ],
        };
    }
}
