using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Reports;

/// <summary>Makes a report of a period that a person chose.</summary>
[Authorize(Capabilities.ReadReports)]
public sealed class MakeReportModel(NexusDbContext db, StatusReport status) : PageModel
{
    public sealed class ReportInput
    {
        [Required(ErrorMessage = "Enter the first day.")] public DateOnly? From { get; set; }
        [Required(ErrorMessage = "Enter the last day.")] public DateOnly? To { get; set; }
    }

    [BindProperty] public ReportInput Input { get; set; } = new();

    /// <summary>In UTC, like the history.</summary>
    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    /// <summary>The history doesn't go back further.</summary>
    public static DateOnly Oldest => Today.AddDays(-HistoryEvent.Kept.Days);

    public void OnGet() => Input = new() { From = Today.AddDays(-6), To = Today };

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (Input.From < Oldest)
            ModelState.AddModelError("Input.From", $"The history is kept for a year, so the first day can't be before {Oldest:yyyy-MM-dd}.");
        if (Input.To > Today)
            ModelState.AddModelError("Input.To", "The last day can't be after today.");
        if (Input.From > Input.To)
            ModelState.AddModelError("Input.To", "The last day can't be before the first.");
        if (!ModelState.IsValid)
            return Page();

        var report = await status.MakeAsync(Start(Input.From!.Value), Start(Input.To!.Value.AddDays(1)), DateTimeOffset.UtcNow, User.Identity!.Name!, ct);
        db.Reports.Add(report);
        db.Record(User, "report.made", report.Title, null, null);
        await db.SaveChangesAsync(ct);
        return Redirect($"/reports/{report.Id}");

        static DateTimeOffset Start(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
    }
}
