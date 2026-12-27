using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Devices;

/// <summary>A person says where a device is plugged in.</summary>
[Authorize(Capabilities.EditInventory)]
public sealed class EditConnectionModel(NexusDbContext db) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }

    /// <summary>"device", or "device/port".</summary>
    [BindProperty] public string? Uplink { get; set; }
    [BindProperty] public Guid? Port { get; set; }
    public string DeviceName { get; private set; } = "";
    public List<Device> Targets { get; private set; } = [];
    public List<NetworkInterface> Own { get; private set; } = [];
    public bool Exists => _link is not null;
    private Link? _link;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        (Uplink, Port) = (_link is null ? null : _link.UplinkInterfaceId is { } port ? $"{_link.UplinkId}/{port}" : _link.UplinkId.ToString(), _link?.InterfaceId);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        var parts = (Uplink ?? "").Split('/');
        var device = Targets.Find(d => d.Id.ToString() == parts[0]);
        var port = parts.Length > 1 ? device?.Interfaces.Find(i => i.Id.ToString() == parts[1]) : null;
        if (device is null || (parts.Length > 1 && port is null))
            ModelState.AddModelError("Uplink", "Choose where it is plugged in.");
        else if (port is not null && await db.Links.FirstOrDefaultAsync(l => l.UplinkInterfaceId == port.Id && l.DeviceId != DeviceId, ct) is { } taken)
            ModelState.AddModelError("Uplink", $"{(await db.Devices.AsNoTracking().SingleAsync(d => d.Id == taken.DeviceId, ct)).Name} is already entered for this port.");
        else if (await db.Links.AnyAsync(l => l.DeviceId == device.Id && l.UplinkId == DeviceId, ct))
            ModelState.AddModelError("Uplink", $"{device.Name} is already entered as plugged into {DeviceName}.");
        if (Port is not null && !Own.Exists(i => i.Id == Port))
            ModelState.AddModelError("Port", "Choose one of its ports.");
        if (!ModelState.IsValid)
            return Page();

        var before = Describe();
        if (_link is null)
            db.Links.Add(_link = new() { DeviceId = DeviceId });
        (_link.UplinkId, _link.UplinkInterfaceId, _link.InterfaceId) = (device!.Id, port?.Id, Port);
        db.Record(User, "connection.entered", DeviceName, before, Describe());
        await db.SaveChangesAsync(ct);
        return Redirect($"/devices/{DeviceId}");
    }

    public async Task<IActionResult> OnPostRemoveAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct) || _link is null)
            return NotFound();
        db.Links.Remove(_link);
        db.Record(User, "connection.removed", DeviceName, Describe(), null);
        await db.SaveChangesAsync(ct);
        return Redirect($"/devices/{DeviceId}");
    }

    private object? Describe() => _link is null ? null : new
    {
        To = Targets.Find(d => d.Id == _link.UplinkId)?.Name, Port = Targets.Find(d => d.Id == _link.UplinkId)?.Interfaces.Find(i => i.Id == _link.UplinkInterfaceId)?.Name, OwnPort = Own.Find(i => i.Id == _link.InterfaceId)?.Name,
    };

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().Where(d => d.Status != DeviceStatus.Retired || d.Id == DeviceId).Include(d => d.Interfaces).ToListAsync(ct);
        if (devices.Find(d => d.Id == DeviceId) is not { } device)
            return false;
        DeviceName = device.Name;
        Own = [.. device.Interfaces.Where(i => i.Kind == InterfaceKind.Physical).OrderBy(i => Labels.SortKey(i.Name), StringComparer.Ordinal)];
        Targets = [.. devices.Where(d => d.Id != DeviceId && (d.Kind is DeviceKind.Switch or DeviceKind.Router or DeviceKind.AccessPoint or DeviceKind.PatchPanel || d.Interfaces.Count(i => i.Kind == InterfaceKind.Physical) > 2)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
        _link = await db.Links.FirstOrDefaultAsync(l => l.DeviceId == DeviceId, ct);
        return true;
    }
}
