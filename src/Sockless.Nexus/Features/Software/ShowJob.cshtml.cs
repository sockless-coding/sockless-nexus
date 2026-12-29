using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Software;

/// <summary>A preview, or what became of it. Operators may look; the handlers check for more.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ShowJobModel(NexusDbContext db, SoftwareChanger changer, PasswordCheck passwords) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    public SoftwareJob Job { get; private set; } = null!;
    public List<string> Lines { get; private set; } = [];
    public bool MayConfirm => Job.State == JobState.Planned && Job.By == User.Identity!.Name && User.Can(Capabilities.ChangeDevices);
    public bool MayCancel => Job.State is JobState.Asked or JobState.Planned or JobState.Confirmed && User.Can(Capabilities.ChangeDevices);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public Task<IActionResult> OnPostConfirmAsync(string? password, CancellationToken ct) => DoAsync(() => changer.ConfirmAsync(User, Id, ct), ct, () => passwords.IsConfirmedAsync(this, password, Job.Summary, Job.IsDanger));

    public Task<IActionResult> OnPostCancelAsync(CancellationToken ct) => DoAsync(() => changer.CancelAsync(User, Id, ct), ct);

    private async Task<IActionResult> DoAsync(Func<Task> action, CancellationToken ct, Func<Task<bool>>? isConfirmed = null)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        if (isConfirmed is not null && !await isConfirmed())
            return Page();
        try
        {
            await action();
            return Redirect($"/software/jobs/{Id}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.SoftwareJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == Id, ct) is not { } job)
            return false;
        Job = job;
        Lines = await db.SoftwareLogs.AsNoTracking().Where(l => l.JobId == Id).Select(l => l.Lines).FirstOrDefaultAsync(ct) ?? [];
        return true;
    }
}
