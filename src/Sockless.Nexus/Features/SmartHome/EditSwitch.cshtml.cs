using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.HomeAssistant;

namespace Sockless.Nexus.Features.SmartHome;

/// <summary>One light or plug: which device it is, whether it is important, or that it may no longer be switched.</summary>
[Authorize(Capabilities.ManageSources)]
public sealed class EditSwitchModel(NexusDbContext db, SwitchChoices choices) : PageModel
{
    /// <summary>For what only Home Assistant knows, such as a plug that works through a cloud.</summary>
    public const string AsNew = "new";

    [BindProperty(SupportsGet = true)] public Guid SourceId { get; set; }
    [BindProperty(SupportsGet = true)] public string Entity { get; set; } = "";
    [BindProperty] public string? Device { get; set; }
    [BindProperty] public bool IsImportant { get; set; }

    public HomeSwitch? Item { get; private set; }
    public SwitchLink? Link { get; private set; }
    public List<Device> Devices { get; private set; } = [];
    public string Name => Item is null ? Entity : Item.Name + (Item.Part is null ? "" : $", {Item.Part}");

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } source)
            return NotFound();
        IsImportant = Link?.IsImportant == true;
        Device = Link?.DeviceId.ToString() ?? (Item is null ? null : SwitchChoices.Find(Item, source.Id, Devices, await db.Records.AsNoTracking().Where(r => r.DeviceId != null && r.MissingSince == null).ToListAsync(ct))?.Device.Id.ToString());
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } source)
            return NotFound();
        if (Item is null)
            ModelState.AddModelError("", "Home Assistant doesn't list it, so it can't be saved.");
        var chosen = Devices.Find(d => d.Id.ToString() == Device);
        if (chosen is null && Device != AsNew)
            ModelState.AddModelError("Device", "Choose a device.");
        if (!ModelState.IsValid)
            return Page();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        var device = chosen is null ? null : await db.Devices.FirstOrDefaultAsync(d => d.Id == chosen.Id, ct);
        if (chosen is null)
        {
            db.Devices.Add(device = new());
            (device.Entered.Name, device.Entered.Model) = (Item!.Name, Item.Model);
            SwitchChoices.SetKind(device, Item);
            db.Record(User, "device.created", device.Name, null, device.Snapshot());
        }
        if (device is null || !SwitchChoices.Fits(device))
            return NotFound(); // changed in the meantime
        SwitchChoices.SetKind(device, Item!);
        var link = await db.SwitchLinks.FirstOrDefaultAsync(l => l.SourceId == source.Id && l.Entity == Entity, ct);
        var before = link?.Snapshot();
        if (link is not null && link.HomeDevice != Item!.Device)
        {
            db.SwitchLinks.Remove(link); // the name went to another device
            await db.SaveChangesAsync(ct);
            link = null;
        }
        if (link is null)
            db.SwitchLinks.Add(link = new() { SourceId = source.Id, Entity = Entity, HomeDevice = Item!.Device });
        (link.DeviceId, link.Part, link.IsImportant) = (device.Id, Item!.Part, IsImportant);
        db.Record(User, before is null ? "switch.allowed" : "switch.updated", device.Name, before, link.Snapshot());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        this.Notify($"{device.Name} was saved.");
        return Redirect("/smart-home/switching");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        if (await db.SwitchLinks.FirstOrDefaultAsync(l => l.SourceId == SourceId && l.Entity == Entity, ct) is not { } link)
            return NotFound();
        db.SwitchLinks.Remove(link);
        db.Record(User, "switch.stopped", (await db.Devices.AsNoTracking().FirstAsync(d => d.Id == link.DeviceId, ct)).Name, link.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        this.Notify("It can't be switched from Nexus any more.");
        return Redirect("/smart-home/switching");
    }

    private async Task<Source?> LoadAsync(CancellationToken ct)
    {
        if (!HomeAssistantSwitches.IsSwitch(Entity) || (await choices.SourcesAsync(ct)).Find(s => s.Id == SourceId) is not { } source)
            return null;
        Link = await db.SwitchLinks.AsNoTracking().FirstOrDefaultAsync(l => l.SourceId == SourceId && l.Entity == Entity, ct);
        try
        {
            Item = (await choices.ListAsync(source, ct)).Find(i => i.Entity == Entity);
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", $"Home Assistant can't be read now. {e.Message}");
        }
        if (Item is null && Link is null && ModelState.IsValid)
            return null;
        Devices = [.. (await db.Devices.AsNoTracking().Include(d => d.Interfaces).ToListAsync(ct)).Where(SwitchChoices.Fits).OrderBy(d => !d.IsSmartHome).ThenBy(d => Labels.SortKey(d.Name), StringComparer.CurrentCulture)];
        return source;
    }
}
