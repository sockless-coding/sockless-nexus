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

    /// <summary>What every source says about it, the most trusted first.</summary>
    public List<(SourceRecord Record, Source Source)> Records { get; private set; } = [];

    /// <summary>A switch has ports. For other devices they are interfaces like any other, unless something is known that only ports have.</summary>
    public bool ShowsPorts => Device.Kind == DeviceKind.Switch || Device.Interfaces.Exists(i => i.Kind == InterfaceKind.Physical && (i.UntaggedVlan is not null || i.TaggedVlans.Count > 0 || i.Poe is not null || i.IsUp is not null));
    public IEnumerable<NetworkInterface> Ports => Device.Interfaces.Where(i => ShowsPorts && i.Kind == InterfaceKind.Physical).OrderBy(i => Labels.SortKey(i.Name), StringComparer.Ordinal);
    public IEnumerable<NetworkInterface> Interfaces => Device.Interfaces.Where(i => !ShowsPorts || i.Kind != InterfaceKind.Physical).OrderBy(i => Labels.SortKey(i.Name), StringComparer.Ordinal);

    /// <summary>The switch or access point that a source says it hangs off.</summary>
    public Device? Uplink { get; private set; }
    public bool IsWireless { get; private set; }

    private Dictionary<int, string> _vlans = [];
    public string Vlan(int id) => _vlans.TryGetValue(id, out var name) ? $"{id} {name}" : $"{id}";

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).FirstOrDefaultAsync(d => d.Id == Id, ct) is not { } device)
            return NotFound();
        Device = device;
        Parent = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == device.HostId, ct);
        Children = [.. (await db.Devices.AsNoTracking().Where(d => d.ParentId == Id || (d.ParentId == null && d.DiscoveredParentId == Id)).ToListAsync(ct)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
        LocationPath = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct)).Path(device.LocationId);
        var sources = await db.Sources.AsNoTracking().ToDictionaryAsync(s => s.Id, ct);
        Records = [.. (await db.Records.AsNoTracking().Where(r => r.DeviceId == Id).ToListAsync(ct)).OrderBy(r => r.MissingSince is not null).ThenBy(r => Source.Rank(sources[r.SourceId].Kind)).Select(r => (r, sources[r.SourceId]))];

        if (Records.Select(r => r.Record).FirstOrDefault(r => r is { MissingSince: null, Facts.UplinkKey: not null }) is { } record)
        {
            IsWireless = record.Facts.IsWireless;
            Uplink = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id != Id && db.Records.Any(r => r.SourceId == record.SourceId && r.Key == record.Facts.UplinkKey && r.DeviceId == d.Id), ct);
        }
        // The names that the device itself uses, then those of the networks.
        _vlans = Records.SelectMany(r => r.Record.Facts.Vlans.Select(v => (v.Id, v.Name)))
            .Concat((await db.Networks.AsNoTracking().Where(n => n.VlanId != null).ToListAsync(ct)).Select(n => (n.VlanId!.Value, n.Name))).DistinctBy(v => v.Item1).ToDictionary();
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
