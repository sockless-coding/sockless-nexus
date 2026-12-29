using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Power;

/// <summary>Asks a machine with an agent to shut down. Leads to a preview.</summary>
[Authorize(Capabilities.ChangeDevices)]
public sealed class ShutDownDeviceModel(NexusDbContext db, SoftwareChanger changer) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }
    public Device Device { get; private set; } = null!;
    private Guid _agent;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        try
        {
            return Redirect($"/software/jobs/{(await changer.AskAsync(User, _agent, WorkAction.ShutDown, [], false, false, ct)).Id}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == DeviceId, ct) is not { } device
            || await db.Records.Where(r => r.DeviceId == DeviceId && r.Key == "host" && db.Machines.Any(m => m.SourceId == r.SourceId)).Select(r => (Guid?)r.SourceId).FirstOrDefaultAsync(ct) is not { } agent)
            return false;
        (Device, _agent) = (device, agent);
        return true;
    }
}
