using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Reports;

/// <summary>Makes a report of a kind, and for some kinds a period, that a person chose.</summary>
[Authorize(Capabilities.ReadReports)]
public sealed class MakeReportModel(NexusDbContext db, StatusReport status, RiskReport risks, LabReport lab, IncidentReport incident) : PageModel
{
    public sealed class ReportInput
    {
        public DateOnly? From { get; set; }
        public DateOnly? To { get; set; }

        /// <summary>For an incident, in UTC.</summary>
        public DateTime? Start { get; set; }
        public DateTime? End { get; set; }
    }

    [BindProperty(SupportsGet = true)] public ReportKind Kind { get; set; }
    [BindProperty] public ReportInput Input { get; set; } = new();

    /// <summary>In UTC, like the history.</summary>
    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    /// <summary>The history doesn't go back further.</summary>
    public static DateOnly Oldest => Today.AddDays(-HistoryEvent.Kept.Days);

    public void OnGet() => Input = new() { From = Today.AddDays(-6), To = Today, Start = Minute(DateTime.UtcNow.AddHours(-6)), End = Minute(DateTime.UtcNow.AddMinutes(1)) };

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (Kind == ReportKind.Status)
            CheckDays();
        if (Kind == ReportKind.Incident)
            CheckTimes();
        if (!ModelState.IsValid)
            return Page();

        var (now, by) = (DateTimeOffset.UtcNow, User.Identity!.Name!);
        var report = Kind switch
        {
            ReportKind.Risks => await risks.MakeAsync(now, by, ct),
            ReportKind.Lab => await lab.MakeAsync(now, by, ct),
            ReportKind.Incident => await incident.MakeAsync(Utc(Input.Start!.Value), Utc(Input.End!.Value), now, by, ct),
            _ => await status.MakeAsync(Utc(Input.From!.Value.ToDateTime(default)), Utc(Input.To!.Value.AddDays(1).ToDateTime(default)), now, by, ct),
        };
        db.Reports.Add(report);
        db.Record(User, "report.made", report.Title, null, null);
        await db.SaveChangesAsync(ct);
        return Redirect($"/reports/{report.Id}");
    }

    private void CheckDays()
    {
        if (Input.From is null)
            ModelState.AddModelError("Input.From", "Enter the first day.");
        if (Input.To is null)
            ModelState.AddModelError("Input.To", "Enter the last day.");
        if (Input.From < Oldest)
            ModelState.AddModelError("Input.From", $"The history is kept for a year, so the first day can't be before {Oldest:yyyy-MM-dd}.");
        if (Input.To > Today)
            ModelState.AddModelError("Input.To", "The last day can't be after today.");
        if (Input.From > Input.To)
            ModelState.AddModelError("Input.To", "The last day can't be before the first.");
    }

    private void CheckTimes()
    {
        if (Input.Start is null)
            ModelState.AddModelError("Input.Start", "Enter when it began.");
        if (Input.End is null)
            ModelState.AddModelError("Input.End", "Enter when it ended, or the time of now.");
        if (Input.Start < Oldest.ToDateTime(default))
            ModelState.AddModelError("Input.Start", $"The history is kept for a year, so this can't be before {Oldest:yyyy-MM-dd}.");
        if (Input.Start > DateTime.UtcNow)
            ModelState.AddModelError("Input.Start", "This can't be in the future. Times are in UTC.");
        if (Input.Start >= Input.End)
            ModelState.AddModelError("Input.End", "The end has to be after the beginning.");
        if (Input.End - Input.Start > IncidentReport.Longest)
            ModelState.AddModelError("Input.End", $"At most {IncidentReport.Longest.Days} days. For a longer period, make a status report.");
    }

    private static DateTime Minute(DateTime at) => new(at.Year, at.Month, at.Day, at.Hour, at.Minute, 0);
    private static DateTimeOffset Utc(DateTime at) => new(DateTime.SpecifyKind(at, DateTimeKind.Unspecified), TimeSpan.Zero);
}
