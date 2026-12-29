using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Software;

/// <summary>The previews of several machines, confirmed together, and what became of them. Operators may look; the handlers check for more.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ShowBatchModel(NexusDbContext db, SoftwareChanger changer, PasswordCheck passwords) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    public List<SoftwareJob> Jobs { get; private set; } = [];
    public List<SoftwareJob> Preparing => Jobs.FindAll(j => j.State == JobState.Asked);
    public List<SoftwareJob> Ready => Jobs.FindAll(j => j.State == JobState.Planned);
    public List<SoftwareJob> Working => Jobs.FindAll(j => j.State is JobState.Confirmed or JobState.Running);

    /// <summary>Those that were done, and said that they still need a restart.</summary>
    public List<string> NeedRestart { get; private set; } = [];
    /// <summary>What those that are at work said last.</summary>
    public Dictionary<Guid, string> LastLines { get; private set; } = [];
    public bool CanChange => User.Can(Capabilities.ChangeDevices);

    /// <summary>Only when every preview is there. Otherwise one could appear between looking at the page and pressing the button.</summary>
    public bool MayConfirm => CanChange && Preparing.Count == 0 && Ready.Count > 0 && Jobs[0].By == User.Identity!.Name;

    /// <summary>All of them, or those that take part when some were left out.</summary>
    public string Summary => SoftwareJob.SummaryOf(Jobs.FindAll(j => j.State != JobState.Cancelled) is { Count: > 0 } some ? some : Jobs);

    public static bool MayLeaveOut(SoftwareJob job) => job.State is JobState.Asked or JobState.Planned or JobState.Confirmed;

    public static string Describe(SoftwareJob job)
    {
        if (job.Action == WorkAction.Restart)
            return "Restart";
        if (job.Action == WorkAction.ShutDown)
            return "Shut down";
        var (updated, security) = (job.Changes.Count(c => c is { From: not null, To: not null }), job.Changes.Count(c => c is { IsSecurity: true, To: not null }));
        string[] parts = [updated > 0 ? $"{updated} {(updated == 1 ? "update" : "updates")}" : "", security > 0 ? $"{security} for security" : "", job.Changes.Count(c => c.From is null) is > 0 and var added ? $"{added} new" : "", job.Changes.Count(c => c.To is null) is > 0 and var removed ? $"{removed} removed" : ""];
        return string.Join(", ", parts.Where(p => p != ""));
    }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    /// <param name="jobs">The previews that were on the page. They are in the address, because the dialog for the password only sends that along.</param>
    public async Task<IActionResult> OnPostConfirmAsync([FromQuery] List<Guid> jobs, string? password, CancellationToken ct)
    {
        if (!CanChange)
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        var seen = Jobs.FindAll(j => jobs.Contains(j.Id));
        if (seen.Count == 0)
        {
            ModelState.AddModelError("", "There is nothing here to confirm.");
            return Page();
        }
        if (!await passwords.IsConfirmedAsync(this, password, SoftwareJob.SummaryOf(seen), seen.Exists(j => j.IsDanger)))
            return Page();
        try
        {
            var refused = await changer.ConfirmAsync(User, [.. seen.Select(j => j.Id)], ct);
            if (refused.Count == 0)
                return Redirect($"/software/batches/{Id}");
            foreach (var (machine, why) in refused)
                ModelState.AddModelError("", $"{machine}: {why}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
        }
        await LoadAsync(ct);
        return Page();
    }

    public Task<IActionResult> OnPostLeaveOutAsync(Guid job, CancellationToken ct) => LeaveOutAsync(j => j.Id == job && MayLeaveOut(j), ct);

    /// <summary>Goes on without those that didn't answer yet.</summary>
    public Task<IActionResult> OnPostDontWaitAsync(CancellationToken ct) => LeaveOutAsync(j => j.State == JobState.Asked, ct);
    public Task<IActionResult> OnPostCancelAsync(CancellationToken ct) => LeaveOutAsync(MayLeaveOut, ct);

    private async Task<IActionResult> LeaveOutAsync(Predicate<SoftwareJob> which, CancellationToken ct)
    {
        if (!CanChange)
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        foreach (var job in Jobs.FindAll(which))
            try
            {
                await changer.CancelAsync(User, job.Id, ct);
            }
            catch (SourceException e)
            {
                ModelState.AddModelError("", $"{job.Machine}: {e.Message}");
            }
        if (ModelState.IsValid)
            return Redirect($"/software/batches/{Id}");
        await LoadAsync(ct);
        return Page();
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        Jobs = [.. (await db.SoftwareJobs.AsNoTracking().Where(j => j.BatchId == Id).ToListAsync(ct)).OrderBy(j => Labels.SortKey(j.Machine), StringComparer.Ordinal)];
        var done = Jobs.Where(j => j is { State: JobState.Applied or JobState.Partial, Restarted: false, Action: not WorkAction.ShutDown }).Select(j => j.SourceId).ToList();
        var waiting = await db.Machines.Where(m => m.RestartNeeded && done.Contains(m.SourceId)).Select(m => m.SourceId).ToListAsync(ct);
        NeedRestart = [.. Jobs.Where(j => j.SourceId is { } id && waiting.Contains(id)).Select(j => j.Machine)];
        var busy = Jobs.Where(j => j.State is JobState.Asked or JobState.Running).Select(j => j.Id).ToList();
        LastLines = (await db.SoftwareLogs.AsNoTracking().Where(l => busy.Contains(l.JobId)).ToListAsync(ct)).Where(l => l.Lines.Count > 0).ToDictionary(l => l.JobId, l => l.Lines[^1]);
        return Jobs.Count > 0;
    }
}
