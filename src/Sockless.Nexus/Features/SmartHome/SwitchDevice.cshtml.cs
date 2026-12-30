using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.SmartHome;

/// <summary>Turns one light or plug on or off. One on which something depends leads to a preview, for an Admin.</summary>
[Authorize(Capabilities.SwitchDevices)]
public sealed class SwitchDeviceModel(NexusDbContext db, DeviceChanger changer, OutageReader outages) : PageModel
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(12);

    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    [BindProperty(SupportsGet = true)] public string? Back { get; set; }
    public Device Device { get; private set; } = null!;
    public string Return => Back is not null && Url.IsLocalUrl(Back) ? Back : "/smart-home";

    /// <summary>There is nothing to see here: the buttons are where the devices are.</summary>
    public IActionResult OnGet() => Redirect(Return);

    public async Task<IActionResult> OnPostAsync(bool? on, CancellationToken ct)
    {
        if (on is not { } to || await db.SwitchLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Id == Id, ct) is not { } link)
            return NotFound();
        Device = await db.Devices.AsNoTracking().FirstAsync(d => d.Id == link.DeviceId, ct);
        var what = Device.Name + (link.Part is null ? "" : $", {link.Part}");
        try
        {
            if (User.Can(Capabilities.ChangeDevices) && ChangeRules.NeedsConfirmation(link, await outages.ReadAsync(ct)))
                return Redirect($"/changes/{(await changer.ProposeAsync(User, link.SourceId, link.DeviceId, link.To(to), null, ct)).Id}");
            if (await changer.SwitchAsync(User, Id, to, ct) is not var (change, finished))
                this.Notify($"{what} is {(to ? "on" : "off")} already.");
            else
            {
                await Task.WhenAny(finished, Task.Delay(Wait, ct));
                if (await db.Changes.AsNoTracking().Where(c => c.Id == change).Select(c => c.Outcome).FirstAsync(ct) != ChangeOutcome.Applied)
                    return Redirect($"/changes/{change}"); // that page says what went wrong, or follows it
                this.Notify($"{what} is {(to ? "on" : "off")}.");
            }
            return Redirect(Return);
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }
}
