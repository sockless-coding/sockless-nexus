using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Devices;

/// <summary>One device. Everyone may look; the handlers that change something check for more.</summary>
[Authorize(Capabilities.View)]
public sealed class GetDeviceModel(NexusDbContext db) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }

    public Device Device { get; private set; } = null!;
    public Device? Parent { get; private set; }
    public List<Device> Children { get; private set; } = [];
    public string? LocationPath { get; private set; }
    public IEnumerable<NetworkInterface> Interfaces => Device.Interfaces.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).FirstOrDefaultAsync(d => d.Id == Id, ct) is not { } device)
            return NotFound();
        Device = device;
        Parent = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == device.ParentId, ct);
        Children = [.. (await db.Devices.AsNoTracking().Where(d => d.ParentId == Id).ToListAsync(ct)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
        LocationPath = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct)).Path(device.LocationId);
        return Page();
    }

    public Task<IActionResult> OnPostRetireAsync(CancellationToken ct) => SetStatusAsync(DeviceStatus.Retired, "device.retired", ct);
    public Task<IActionResult> OnPostRestoreAsync(CancellationToken ct) => SetStatusAsync(DeviceStatus.Active, "device.restored", ct);

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.EditInventory))
            return Forbid();
        if (await db.Devices.FirstOrDefaultAsync(d => d.Id == Id, ct) is not { } device)
            return NotFound();
        db.Devices.Remove(device);
        db.Record(User, "device.deleted", device.Name, device.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        this.Notify($"{device.Name} was deleted.");
        return Redirect("/devices");
    }

    private async Task<IActionResult> SetStatusAsync(DeviceStatus status, string action, CancellationToken ct)
    {
        if (!User.Can(Capabilities.EditInventory))
            return Forbid();
        if (await db.Devices.FirstOrDefaultAsync(d => d.Id == Id, ct) is not { } device)
            return NotFound();
        var before = device.Snapshot();
        device.Status = status;
        db.Record(User, action, device.Name, before, device.Snapshot());
        await db.SaveChangesAsync(ct);
        return Redirect($"/devices/{Id}");
    }
}
