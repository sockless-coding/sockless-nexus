using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Reports;

/// <summary>Whether reports are made by themselves, and whether anyone hears about them.</summary>
[Authorize(Capabilities.ManageReports)]
public sealed class EditScheduleModel(NexusDbContext db, MakeReports maker) : PageModel
{
    public sealed class ScheduleInput
    {
        [EnumDataType(typeof(ReportCadence))] public ReportCadence Cadence { get; set; }
        public TimeOnly At { get; set; }
        public bool Send { get; set; }
        public bool Summarise { get; set; }
        [StringLength(300)] public string? Address { get; set; }
    }

    [BindProperty] public ScheduleInput Input { get; set; } = new();
    public bool HasReceiver { get; private set; }
    public string? DeliveryProblem => maker.DeliveryProblem;

    public async Task OnGetAsync(CancellationToken ct)
    {
        var schedule = await LoadAsync(ct) ?? new();
        Input = new() { Cadence = schedule.Cadence, At = schedule.At, Send = schedule.Send, Summarise = schedule.Summarise, Address = schedule.Address.OrNull() ?? $"{Request.Scheme}://{Request.Host}" };
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var existing = await LoadAsync(ct);
        var address = "";
        if (Input.Address.OrNull() is { } text)
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri is { Host: not "", UserInfo: "", AbsolutePath: "/", Query: "", Fragment: "" })
                address = uri.GetLeftPart(UriPartial.Authority);
            else
                ModelState.AddModelError("Input.Address", "Enter only the address of Nexus, such as https://nexus.example.com.");
        else if (Input.Send)
            ModelState.AddModelError("Input.Address", "Enter where people open Nexus. The message has a link to the report.");
        if (!ModelState.IsValid)
            return Page();

        var schedule = existing ?? new();
        var before = schedule.Snapshot();
        (schedule.Cadence, schedule.At, schedule.Send, schedule.Summarise, schedule.Address) = (Input.Cadence, Input.At, Input.Send, Input.Summarise, address);
        // Starts with the next one. Otherwise saving would make a report at once.
        schedule.LastDue = schedule.DueAt(DateTimeOffset.UtcNow) ?? default;
        if (existing is null)
            db.ReportSchedules.Add(schedule);
        db.Record(User, "reports.scheduled", "Reports", before, schedule.Snapshot());
        await db.SaveChangesAsync(ct);
        this.Notify(schedule.Cadence == ReportCadence.Off ? "Saved. Reports are only made when somebody asks for one." : "Saved. The next report comes by itself.");
        return Redirect("/reports");
    }

    private async Task<ReportSchedule?> LoadAsync(CancellationToken ct)
    {
        HasReceiver = await db.AlertSettings.AsNoTracking().SingleOrDefaultAsync(ct) is { HasReceiver: true };
        return await db.ReportSchedules.SingleOrDefaultAsync(ct);
    }
}
