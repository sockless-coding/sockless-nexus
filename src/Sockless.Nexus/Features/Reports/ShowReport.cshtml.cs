using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Reports;

/// <summary>A report as it was made. Only the links are of now: a device that was deleted since has none.</summary>
[Authorize(Capabilities.ReadReports)]
public sealed class ShowReportModel(NexusDbContext db, LanguageModel model, SummariseReport summarise) : PageModel
{
    private HashSet<Guid> _devices = [];

    public Report Report { get; private set; } = null!;
    public ModelReady Model { get; private set; } = null!;

    /// <summary>The one before it of the same kind, to see what became better or worse.</summary>
    public Report? Earlier { get; private set; }
    public bool IsWriting => SummariseReport.IsWriting(Report);

    public async Task<IActionResult> OnGetAsync(Guid id, CancellationToken ct)
    {
        if (await db.Reports.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct) is not { } report)
            return NotFound();
        Report = report;
        Model = await model.ReadyAsync(ct);
        if (report.Kind is ReportKind.Status or ReportKind.Risks)
            Earlier = await db.Reports.AsNoTracking().Where(r => r.Kind == report.Kind && r.MadeAt < report.MadeAt).OrderByDescending(r => r.MadeAt).FirstOrDefaultAsync(ct);
        var named = report.Sections.SelectMany(s => s.Rows).Select(r => r.DeviceId).OfType<Guid>().Distinct().ToList();
        _devices = await db.Devices.Where(d => named.Contains(d.Id)).Select(d => d.Id).ToHashSetAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostSummariseAsync(Guid id, CancellationToken ct)
    {
        if (await db.Reports.SingleOrDefaultAsync(r => r.Id == id, ct) is not { } report)
            return NotFound();
        if (report.CanSummarise && !SummariseReport.IsWriting(report))
            await summarise.StartAsync(report, ct);
        return Redirect($"/reports/{id}");
    }

    public async Task<IActionResult> OnPostDeleteAsync(Guid id, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ManageReports))
            return Forbid();
        if (await db.Reports.SingleOrDefaultAsync(r => r.Id == id, ct) is not { } report)
            return NotFound();
        db.Reports.Remove(report);
        db.Record(User, "report.deleted", report.Title, null, null);
        await db.SaveChangesAsync(ct);
        this.Notify("The report was deleted.");
        return Redirect("/reports");
    }

    public string? LinkOf(ReportRow row) => row.Link ?? (row.DeviceId is { } id && _devices.Contains(id) ? $"/devices/{id}" : null);
}
