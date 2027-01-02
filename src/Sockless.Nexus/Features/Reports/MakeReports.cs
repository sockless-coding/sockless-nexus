using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Notifications;

namespace Sockless.Nexus.Features.Reports;

/// <summary>Makes the reports that are due, and tells the receivers of alerts about them. It only reads what is stored.</summary>
public sealed class MakeReports(IServiceScopeFactory scopes, DatabaseStartup database, LanguageModel model, ILogger<MakeReports> logger) : BackgroundService
{
    /// <summary>After this, a message that didn't arrive isn't worth sending any more.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromDays(1);

    /// <summary>Longer than the alerts need to look at everything after a start: the report reads them.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>Why the last message didn't reach someone, or null.</summary>
    public string? DeliveryProblem { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await database.Ready.WaitAsync(ct);
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                await CheckAsync(DateTimeOffset.UtcNow, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Making a report failed; trying again in {Minutes} minutes", Interval.TotalMinutes);
            }
        }
    }

    public async Task CheckAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        if (await db.ReportSchedules.SingleOrDefaultAsync(ct) is not { } schedule)
            return;

        // When Nexus was off for a while, only the last one is made: the others would show the state of now too.
        if (schedule.DueAt(now) is { } due && due > schedule.LastDue)
        {
            var (from, to) = schedule.PeriodBefore(due);
            var report = await scope.ServiceProvider.GetRequiredService<StatusReport>().MakeAsync(from, to, now, null, ct);
            report.SendUntil = schedule.Send ? now + Patience : null;
            db.Reports.Add(report);
            schedule.LastDue = due;
            await db.SaveChangesAsync(ct); // together, so that it is made once
            if (schedule.Summarise && await model.ReadyAsync(ct) is { CanAsk: true })
                await scope.ServiceProvider.GetRequiredService<SummariseReport>().StartAsync(report, ct);
        }

        foreach (var report in await db.Reports.Where(r => r.SendUntil != null).OrderBy(r => r.MadeAt).ToListAsync(ct))
        {
            if (schedule.Send && report.SendUntil > now && !await SendAsync(report))
                continue; // the same again next time
            report.SendUntil = null;
            await db.SaveChangesAsync(ct);
        }

        async Task<bool> SendAsync(Report report)
        {
            if (await db.AlertSettings.AsNoTracking().SingleOrDefaultAsync(ct) is not { HasReceiver: true } receivers)
            {
                DeliveryProblem = "There is nowhere to send it. Set up a webhook or email under Alerts.";
                return false;
            }

            var (title, text) = Write(report, schedule.Address);
            var delivery = await scope.ServiceProvider.GetRequiredService<Notifier>().SendAsync(receivers, title, text, ct);
            DeliveryProblem = delivery.Problems.Count == 0 ? null : string.Join(" ", delivery.Problems);
            return delivery.Arrived;
        }
    }

    /// <summary>Only numbers. A message leaves the network, and what it is about can be read in Nexus.</summary>
    public static (string Title, string Text) Write(Report report, string address)
    {
        List<string> lines = [.. Numbers("Now", true), .. Numbers("In this period", false)];
        if (lines.Count == 0)
            lines.Add("Nothing to report.");
        return ($"Sockless Nexus: {report.Title}", $"{string.Join("\n", lines)}\n\n{address}/reports/{report.Id}");

        IEnumerable<string> Numbers(string when, bool isNow)
        {
            var found = report.Sections.Where(s => s.IsNow == isNow && s.Count > 0).Select(s => $"{s.Title.ToLowerInvariant()}: {s.Count}").ToList();
            return found.Count == 0 ? [] : [$"{when}: {string.Join(", ", found)}."];
        }
    }
}
