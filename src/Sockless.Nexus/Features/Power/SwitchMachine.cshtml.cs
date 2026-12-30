using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Power;

/// <summary>Asks to turn a computer on or off, or to reset it, without the help of its system. Every button leads to a preview.</summary>
[Authorize(Capabilities.ChangeDevices)]
public sealed class SwitchMachineModel(NexusDbContext db, DeviceChanger changer) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }
    public Device Device { get; private set; } = null!;
    public bool? IsOn { get; private set; }
    public string SourceName => _found.Source.Name;
    private (Source Source, string Key) _found;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(MachinePower? to, CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        if (to is not { } wanted || !Enum.IsDefined(wanted))
            return BadRequest();
        try
        {
            return Redirect($"/changes/{(await changer.ProposeAsync(User, _found.Source.Id, DeviceId, new SetMachinePower(_found.Key, wanted), null, ct)).Id}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        var records = await db.Records.AsNoTracking().Where(r => r.DeviceId == DeviceId).ToListAsync(ct);
        if (await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == DeviceId, ct) is not { } device
            || changer.Find(await db.Sources.AsNoTracking().ToListAsync(ct), records, DeviceId, key => new SetMachinePower(key, MachinePower.On)) is not { } found)
            return false;
        (Device, _found, IsOn) = (device, found, records.First(r => r.SourceId == found.Source.Id && r.Key == found.Key).Facts.Hardware?.IsOn);
        return true;
    }
}
