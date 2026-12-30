using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.FloorMaps;

/// <summary>The ways to look at what is on a map. One at a time.</summary>
public enum FloorMapView { Map, List, Unplaced }

/// <summary>One map with its pins. Everyone may look; the handlers that change something check for more.</summary>
[Authorize(Capabilities.View)]
public sealed class ShowFloorMapModel(NexusDbContext db, TopologyReader topology) : PageModel
{
    public sealed record Shown(MapPin Pin, string Name, Device? Device, Rack? Rack)
    {
        public bool IsMissing { get; init; }
        public string Kind => Device?.KindName ?? "Rack";
        public string Icon => Device?.KindIcon ?? "queue-list";
        public string Url => Device is null ? $"/racks/{Rack!.Id}" : $"/devices/{Device.Id}";
        public string Shape => Rack is not null ? "square" : Device!.Kind == DeviceKind.WallOutlet ? "diamond" : "circle";
    }

    public sealed record Thing(Guid Id, string Name, string Kind, string Url);

    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    [BindProperty(SupportsGet = true)] public MapLayer Layer { get; set; }

    [BindProperty(SupportsGet = true)] public FloorMapView View { get; set; }

    /// <summary>What is about to get a place: the page asks where.</summary>
    [BindProperty(SupportsGet = true)] public Guid? Place { get; set; }

    /// <summary>The selected one.</summary>
    [BindProperty(SupportsGet = true)] public Guid? Pin { get; set; }

    public FloorMap Map { get; private set; } = null!;
    public string? LocationPath { get; private set; }
    public List<Shown> All { get; private set; } = [];
    public Shown? Selected => All.Find(s => s.Pin.Id == Pin);

    /// <summary>The selected one is always there, also when it isn't in the layer.</summary>
    public IEnumerable<Shown> Visible => All.Where(s => s.Pin.Id == Pin || IsIn(Layer, s));

    /// <summary>What has no place yet.</summary>
    public List<Thing> Unplaced { get; private set; } = [];
    public Thing? Placing => Unplaced.Find(t => t.Id == Place);
    private TopologyReader.Result _topology = null!;
    private Cabling _cabling = null!;

    public string LinkTo(Guid? pin, MapLayer layer) => $"/maps/{Id}?layer={layer}" + (pin is null ? "" : $"&pin={pin}");
    public string LinkTo(FloorMapView view) => $"/maps/{Id}?layer={Layer}" + (view == FloorMapView.Map ? "" : $"&view={view.ToString().ToLowerInvariant()}");
    public static string Name(MapLayer layer) => layer == MapLayer.SmartHome ? "Smart home" : layer.Label();
    public static string Percent(double part) => (part * 100).ToString("0.##", CultureInfo.InvariantCulture);
    public string NameOf(Guid device) => _topology.Devices[device].Name;
    public string? PortOf(LinkEnd end) => _topology.Devices[end.DeviceId].Interfaces.Find(i => i.Id == end.InterfaceId)?.Name;
    public IEnumerable<List<LinkEnd>> CablesOf(Guid device) => _cabling.Network(device).Select(c => _cabling.Follow(device, c));
    public IEnumerable<Connection> ConnectionsOf(Guid device) => _topology.Topology.Of(device).Where(c => c.Device.DeviceId == device);
    public int WirelessOn(Guid device) => _topology.Topology.Of(device).Count(c => c.IsWireless && c.Uplink.DeviceId == device);
    public IEnumerable<Device> DevicesIn(Rack rack) => rack.Items.Where(i => i.DeviceId is not null).Select(i => _topology.Devices[i.DeviceId!.Value]).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnGetImageAsync(CancellationToken ct) =>
        await db.FloorImages.AsNoTracking().FirstOrDefaultAsync(i => i.MapId == Id, ct) is { } image ? File(image.Content, "image/webp") : NotFound();

    public Task<IActionResult> OnPostPlaceAsync(Guid? thing, string? x, string? y, CancellationToken ct) => ChangeAsync(async () =>
    {
        Place = thing; // an error is shown next to the form
        if (Position(x, y) is not { } at)
            return null;
        if (Unplaced.All(u => u.Id != thing))
        {
            ModelState.AddModelError("", "Choose something that isn't on a map yet.");
            return null;
        }
        var isRack = await db.Racks.AnyAsync(r => r.Id == thing, ct);
        var pin = new MapPin { MapId = Id, DeviceId = isRack ? null : thing, RackId = isRack ? thing : null, X = at.X, Y = at.Y };
        db.Pins.Add(pin);
        db.Record(User, "map.pin-placed", $"{Map.Name}: {Unplaced.Find(u => u.Id == thing)!.Name}", null, pin.Snapshot());
        return LinkTo(pin.Id, Layer);
    }, ct);

    /// <summary>From dragging, the arrow keys or the form.</summary>
    public Task<IActionResult> OnPostMoveAsync(Guid moved, string? x, string? y, CancellationToken ct) => ChangeAsync(() =>
    {
        if (Position(x, y) is not { } at)
            return Task.FromResult<string?>(null);
        if (All.Find(s => s.Pin.Id == moved) is not { } shown)
            return Gone();
        var before = shown.Pin.Snapshot();
        (shown.Pin.X, shown.Pin.Y) = at;
        db.Record(User, "map.pin-moved", $"{Map.Name}: {shown.Name}", before, shown.Pin.Snapshot());
        return Task.FromResult<string?>(LinkTo(moved, Layer));
    }, ct);

    public Task<IActionResult> OnPostRemoveAsync(Guid moved, CancellationToken ct) => ChangeAsync(() =>
    {
        if (All.Find(s => s.Pin.Id == moved) is not { } shown)
            return Gone();
        db.Pins.Remove(shown.Pin);
        db.Record(User, "map.pin-removed", $"{Map.Name}: {shown.Name}", shown.Pin.Snapshot(), null);
        return Task.FromResult<string?>(LinkTo(null, Layer));
    }, ct);

    private Task<string?> Gone()
    {
        ModelState.AddModelError("", "This pin is no longer on the map.");
        return Task.FromResult<string?>(null);
    }

    /// <param name="change">Gives the address to go to, or null when there is an error to show.</param>
    private async Task<IActionResult> ChangeAsync(Func<Task<string?>> change, CancellationToken ct)
    {
        if (!User.Can(Capabilities.EditInventory))
            return Forbid();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (!await LoadAsync(ct))
            return NotFound();
        if (await change() is not { } next)
            return Page();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Redirect(next);
    }

    /// <summary>Read here, and not by the framework, which would expect a comma on a server in some countries.</summary>
    private (double X, double Y)? Position(string? x, string? y)
    {
        if (Read(x) is { } left && Read(y) is { } top)
            return (left, top);
        ModelState.AddModelError("", "Enter a position from 0 to 100 percent.");
        return null;

        static double? Read(string? text) => double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent) && percent is >= 0 and <= 100 ? percent / 100 : null;
    }

    private bool IsIn(MapLayer layer, Shown shown) => layer switch
    {
        MapLayer.Network => shown.Rack is not null || shown.Device!.Kind is DeviceKind.Router or DeviceKind.Switch or DeviceKind.AccessPoint or DeviceKind.PatchPanel or DeviceKind.WallOutlet,
        MapLayer.Wireless => shown.Device is { } device && (device.Kind == DeviceKind.AccessPoint || _topology.Topology.Of(device.Id).Any(c => c.IsWireless)),
        MapLayer.Power => shown.Rack is not null || shown.Device!.Kind is DeviceKind.Ups or DeviceKind.PowerStrip || _cabling.Supply(shown.Device.Id).Count > 0 || _cabling.Supplies(shown.Device.Id).Any(),
        MapLayer.SmartHome => shown.Device is { IsSmartHome: true },
        _ => true,
    };

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        var maps = await db.FloorMaps.Include(m => m.Pins).ToListAsync(ct);
        if (maps.Find(m => m.Id == Id) is not { } map)
            return false;
        Map = map;
        LocationPath = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct)).Path(map.LocationId);
        _topology = await topology.ReadAsync(ct);
        _cabling = new(_topology.Devices, await db.Cables.AsNoTracking().ToListAsync(ct));
        var racks = (await db.Racks.AsNoTracking().Include(r => r.Items).ToListAsync(ct)).ToDictionary(r => r.Id);
        All = [.. map.Pins.Select(p => p.RackId is { } id
            ? new Shown(p, racks[id].Name, null, racks[id]) { IsMissing = DevicesIn(racks[id]).Any(d => d.Status == DeviceStatus.Missing) }
            : new Shown(p, NameOf(p.DeviceId!.Value), _topology.Devices[p.DeviceId.Value], null) { IsMissing = _topology.Devices[p.DeviceId.Value].Status == DeviceStatus.Missing })
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)];

        // What is in a rack is placed with the rack.
        var places = new Places(maps, racks.Values);
        Unplaced = [.. racks.Values.Where(r => places.Find(r.Id) is null).Select(r => new Thing(r.Id, r.Name, "Rack", $"/racks/{r.Id}"))
            .Concat(_topology.Devices.Values.Where(d => Places.HasPlace(d) && places.Find(d.Id) is null && places.RackOf(d.Id) is null).Select(d => new Thing(d.Id, d.Name, d.KindName, $"/devices/{d.Id}")))
            .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)];
        return true;
    }
}
