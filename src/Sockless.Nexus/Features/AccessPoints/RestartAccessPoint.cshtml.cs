using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.AccessPoints;

/// <summary>Asks to restart an access point. Leads to a preview.</summary>
[Authorize(Capabilities.ChangeDevices)]
public sealed class RestartAccessPointModel(NexusDbContext db, DeviceChanger changer) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }
    public Device Device { get; private set; } = null!;
    private (Source Source, string Key) _found;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        try
        {
            return Redirect($"/changes/{(await changer.ProposeAsync(User, _found.Source.Id, DeviceId, new RestartAccessPoint(_found.Key), null, ct)).Id}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == DeviceId, ct) is not { Kind: DeviceKind.AccessPoint } device
            || changer.Find(await db.Sources.AsNoTracking().ToListAsync(ct), await db.Records.AsNoTracking().Where(r => r.DeviceId == DeviceId).ToListAsync(ct), DeviceId, key => new RestartAccessPoint(key)) is not { } found)
            return false;
        (Device, _found) = (device, found);
        return true;
    }
}
