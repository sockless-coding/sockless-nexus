using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Power;

/// <summary>Asks a machine with an agent to wake another device over the network. Leads to a preview.</summary>
[Authorize(Capabilities.ChangeDevices)]
public sealed class WakeDeviceModel(NexusDbContext db, SoftwareChanger changer) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }
    [BindProperty] public string? Way { get; set; }
    public Device Device { get; private set; } = null!;
    public List<WakeWay> Ways { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        try
        {
            return Redirect($"/software/jobs/{(await changer.WakeAsync(User, DeviceId, Way, ct)).Id}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).FirstOrDefaultAsync(d => d.Id == DeviceId, ct) is not { } device || !SoftwareChanger.CanBeWoken(device))
            return false;
        (Device, Ways) = (device, await changer.WaysToWakeAsync(device, ct));
        return true;
    }
}
