using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.FloorMaps;

/// <summary>The ways to look at what is on a map. One at a time.</summary>
public enum FloorMapView { Map, List, Rooms, Unplaced }

/// <summary>What the location of something says about the room that its pin is in.</summary>
public enum RoomFit { Same, Open, Other }

/// <summary>One map with its pins. Everyone may look; the handlers that change something check for more.</summary>
[Authorize(Capabilities.View)]
public sealed class ShowFloorMapModel(NexusDbContext db, TopologyReader topology) : PageModel
{
    public sealed record Shown(MapPin Pin, string Name, Device? Device, Rack? Rack)
    {
        public bool IsMissing { get; init; }
        public Phases Phases { get; init; }
        public MapRoom? Room { get; init; }
        public Guid? LocationId => Device is null ? Rack!.LocationId : Device.LocationId;
        public string Kind => Device?.KindName ?? "Rack";
        public string Icon => Device?.KindIcon ?? "queue-list";
        public string Url => Device is null ? $"/racks/{Rack!.Id}" : $"/devices/{Device.Id}";
        public string Shape => Rack is not null ? "square" : Device!.Kind is DeviceKind.WallOutlet or DeviceKind.PowerOutlet ? "diamond" : "circle";
    }

    public sealed record Thing(Guid Id, string Name, string Kind, string Url, Guid? LocationId);

    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    [BindProperty(SupportsGet = true)] public MapLayer Layer { get; set; }

    [BindProperty(SupportsGet = true)] public FloorMapView View { get; set; }

    /// <summary>What is about to get a place: the page asks where.</summary>
    [BindProperty(SupportsGet = true)] public Guid? Place { get; set; }

    /// <summary>The page asks for a power outlet that isn't in Nexus yet.</summary>
    [BindProperty(SupportsGet = true)] public bool Adding { get; set; }

    /// <summary>What was entered about it, to show again with an error.</summary>
    public sealed record OutletInput(string? Name, Phases Phases, string? X, string? Y, Guid? Inside);
    public OutletInput Outlet { get; private set; } = new(null, Phases.None, null, null, null);

    /// <summary>The selected room.</summary>
    [BindProperty(SupportsGet = true)] public Guid? Room { get; set; }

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
    public List<MapRoom> Rooms { get; private set; } = [];
    public MapRoom? SelectedRoom => Rooms.Find(r => r.Id == Room);
    public IEnumerable<RoomShape> Shapes => Rooms.Select(r => new RoomShape(r, NameOf(r), Ratio, LinkToRoom(r, Layer), r.Id == Room));
    private double Ratio => (double)Map.Width / Map.Height;
    private LocationTree _tree = null!;
    private TopologyReader.Result _topology = null!;
    private Cabling _cabling = null!;

    public string LinkTo(Guid? pin, MapLayer layer) => $"/maps/{Id}?layer={layer}" + (pin is null ? "" : $"&pin={pin}");
    public string LinkToAdd => LinkTo(null, Layer) + "&adding=true";
    public string LinkToRoom(MapRoom room, MapLayer layer) => $"/maps/{Id}?layer={layer}&room={room.Id}";
    public string LinkTo(MapLayer layer) => View != FloorMapView.Map ? $"/maps/{Id}?layer={layer}&view={View.ToString().ToLowerInvariant()}" : SelectedRoom is { } room ? LinkToRoom(room, layer) : LinkTo(Pin, layer);
    public string LinkTo(FloorMapView view) => $"/maps/{Id}?layer={Layer}" + (view == FloorMapView.Map ? "" : $"&view={view.ToString().ToLowerInvariant()}");
    public static string Name(MapLayer layer) => layer == MapLayer.SmartHome ? "Smart home" : layer.Label();
    public static string Percent(double part) => (part * 100).ToString("0.##", CultureInfo.InvariantCulture);
    public string NameOf(Guid device) => _topology.Devices[device].Name;
    public string NameOf(MapRoom room) => _tree.Nodes.Find(n => n.Location.Id == room.LocationId)!.Location.Name;
    public string? PathOf(Guid? location) => _tree.Path(location);
    public IEnumerable<Shown> In(MapRoom room) => All.Where(s => s.Room == room);

    /// <summary>Says that it is in this room, but has no pin.</summary>
    public IEnumerable<Thing> UnplacedIn(MapRoom room)
    {
        var within = _tree.Within(room.LocationId);
        return Unplaced.Where(t => t.LocationId is { } at && within.Contains(at));
    }

    /// <summary>The room to suggest for something, from its location.</summary>
    public MapRoom? RoomFor(Thing thing) => Rooms.Find(r => thing.LocationId is { } at && _tree.Within(r.LocationId).Contains(at));

    /// <summary>Open: it has no location, or only one that the room is in, such as the floor.</summary>
    public RoomFit Fit(Guid? location, MapRoom room) =>
        location is not { } at || at != room.LocationId && _tree.Within(at).Contains(room.LocationId) ? RoomFit.Open
        : _tree.Within(room.LocationId).Contains(at) ? RoomFit.Same : RoomFit.Other;
    public string? PortOf(LinkEnd end) => _topology.Devices[end.DeviceId].Interfaces.Find(i => i.Id == end.InterfaceId)?.Name;
    public IEnumerable<List<LinkEnd>> CablesOf(Guid device) => _cabling.Network(device).Select(c => _cabling.Follow(device, c));
    public IEnumerable<Connection> ConnectionsOf(Guid device) => _topology.Topology.Of(device).Where(c => c.Device.DeviceId == device);
    public IEnumerable<Cable> PowerFrom(Guid device) => _cabling.Supply(device).Where(s => s.Depth == 0).Select(s => s.Cable);
    public IEnumerable<Cable> PowerTo(Guid device) => _cabling.Supplies(device).OrderBy(c => NameOf(c.FromId), StringComparer.CurrentCultureIgnoreCase);

    /// <summary>With its phase, where the map is about power.</summary>
    public string TextOf(Shown shown) => Layer == MapLayer.Power && shown.Phases != Phases.None ? $"{shown.Name} · {shown.Phases}" : shown.Name;
    public int WirelessOn(Guid device) => _topology.Topology.Of(device).Count(c => c.IsWireless && c.Uplink.DeviceId == device);
    public IEnumerable<Device> DevicesIn(Rack rack) => rack.Items.Where(i => i.DeviceId is not null).Select(i => _topology.Devices[i.DeviceId!.Value]).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnGetImageAsync(CancellationToken ct) =>
        await db.FloorImages.AsNoTracking().FirstOrDefaultAsync(i => i.MapId == Id, ct) is { } image ? File(image.Content, "image/webp") : NotFound();

    public Task<IActionResult> OnPostPlaceAsync(Guid? thing, string? x, string? y, Guid? inside, CancellationToken ct) => ChangeAsync(async () =>
    {
        Place = thing; // an error is shown next to the form
        if (Spot(x, y, inside) is not { } at)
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
        await FillInRoomAsync(pin, ct);
        return LinkTo(pin.Id, Layer);
    }, ct);

    /// <summary>A power outlet that isn't in Nexus yet, with its place.</summary>
    /// <param name="another">Asks for the next one, because a house has many.</param>
    public Task<IActionResult> OnPostOutletAsync(string? name, Phases phases, string? x, string? y, Guid? inside, bool another, CancellationToken ct) => ChangeAsync(async () =>
    {
        (Adding, Outlet) = (true, new(name, phases, x, y, inside));
        if (name.OrNull() is not { Length: <= 200 } called)
            ModelState.AddModelError("", "Enter a name of at most 200 characters.");
        if (Spot(x, y, inside) is not { } at || !ModelState.IsValid)
            return null;
        // It was never anywhere else, so its location is that of the map.
        var outlet = new Device { LocationId = Map.RoomAt(at.X, at.Y)?.LocationId ?? Map.LocationId, Phases = phases };
        outlet.Entered.Name = name.OrNull();
        outlet.Choose(DeviceKind.PowerOutlet, null);
        var pin = new MapPin { MapId = Id, DeviceId = outlet.Id, X = at.X, Y = at.Y };
        db.Devices.Add(outlet);
        await db.SaveChangesAsync(ct);
        db.Pins.Add(pin);
        db.Record(User, "device.created", outlet.Name, null, outlet.Snapshot());
        db.Record(User, "map.pin-placed", $"{Map.Name}: {outlet.Name}", null, pin.Snapshot());
        if (another)
            this.Notify($"{outlet.Name} was added.");
        return another ? LinkToAdd : LinkTo(pin.Id, Layer);
    }, ct);

    /// <summary>From dragging, the arrow keys or the form.</summary>
    public Task<IActionResult> OnPostMoveAsync(Guid moved, string? x, string? y, CancellationToken ct) => ChangeAsync(async () =>
    {
        if (Position(x, y) is not { } at)
            return null;
        if (All.Find(s => s.Pin.Id == moved) is not { } shown)
            return await Gone();
        var before = shown.Pin.Snapshot();
        (shown.Pin.X, shown.Pin.Y) = at;
        db.Record(User, "map.pin-moved", $"{Map.Name}: {shown.Name}", before, shown.Pin.Snapshot());
        await FillInRoomAsync(shown.Pin, ct);
        return LinkTo(moved, Layer);
    }, ct);

    /// <summary>Makes the room on the map the location: of one thing, or of everything in the room that doesn't say yet which room it is in.</summary>
    public Task<IActionResult> OnPostUseRoomAsync(Guid? moved, CancellationToken ct) => ChangeAsync(async () =>
    {
        if (moved is { } one)
        {
            if (All.Find(s => s.Pin.Id == one) is not { Room: { } own } shown)
                return await Gone();
            await SetRoomAsync(shown.Pin, own, ct);
            return SelectedRoom is { } back ? LinkToRoom(back, Layer) : LinkTo(one, Layer);
        }
        if (SelectedRoom is not { } room)
        {
            ModelState.AddModelError("", "This room is no longer on the map.");
            return null;
        }
        foreach (var shown in In(room).Where(s => Fit(s.LocationId, room) == RoomFit.Open))
            await SetRoomAsync(shown.Pin, room, ct);
        return LinkToRoom(room, Layer);
    }, ct);

    /// <summary>Only when nobody said which room it is in. Otherwise the page shows the difference.</summary>
    private async Task FillInRoomAsync(MapPin pin, CancellationToken ct)
    {
        if (Map.RoomAt(pin.X, pin.Y) is not { } room)
            return;
        var now = pin.RackId is { } rack ? await db.Racks.Where(r => r.Id == rack).Select(r => r.LocationId).SingleAsync(ct) : _topology.Devices[pin.DeviceId!.Value].LocationId;
        if (Fit(now, room) == RoomFit.Open)
            this.Notify($"{await SetRoomAsync(pin, room, ct)} now has {NameOf(room)} as its location.");
    }

    private async Task<string> SetRoomAsync(MapPin pin, MapRoom room, CancellationToken ct)
    {
        if (pin.RackId is { } id)
        {
            var rack = await db.Racks.SingleAsync(r => r.Id == id, ct);
            var was = rack.Snapshot();
            rack.LocationId = room.LocationId;
            db.Record(User, "rack.updated", rack.Name, was, rack.Snapshot());
            return rack.Name;
        }
        var device = await db.Devices.SingleAsync(d => d.Id == pin.DeviceId, ct);
        var before = device.Snapshot();
        device.LocationId = room.LocationId;
        db.Record(User, "device.updated", device.Name, before, device.Snapshot());
        return device.Name;
    }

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

    /// <summary>A position is more exact than a room, so that goes first. In a room, it is where nothing is yet.</summary>
    private (double X, double Y)? Spot(string? x, string? y, Guid? inside)
    {
        if (!string.IsNullOrWhiteSpace(x) || !string.IsNullOrWhiteSpace(y) || Rooms.Find(r => r.Id == inside) is not { } chosen)
            return Position(x, y);
        var free = Outline.FreeSpot(chosen.Corners, Ratio, [.. Map.Pins.Select(p => new Corner(p.X, p.Y))]);
        return (free.X, free.Y);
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
        MapLayer.Power => shown.Rack is not null || shown.Phases != Phases.None || shown.Device!.Kind is DeviceKind.PowerOutlet or DeviceKind.Ups or DeviceKind.PowerStrip || _cabling.Supply(shown.Device.Id).Count > 0 || _cabling.Supplies(shown.Device.Id).Any(),
        MapLayer.SmartHome => shown.Device is { IsSmartHome: true },
        _ => true,
    };

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        var maps = await db.FloorMaps.Include(m => m.Pins).Include(m => m.Rooms).AsSplitQuery().ToListAsync(ct);
        if (maps.Find(m => m.Id == Id) is not { } map)
            return false;
        Map = map;
        _tree = new(await db.Locations.AsNoTracking().ToListAsync(ct));
        LocationPath = _tree.Path(map.LocationId);
        Rooms = [.. map.Rooms.OrderBy(NameOf, StringComparer.CurrentCultureIgnoreCase)];
        _topology = await topology.ReadAsync(ct);
        _cabling = new(_topology.Devices, await db.Cables.AsNoTracking().ToListAsync(ct));
        var racks = (await db.Racks.AsNoTracking().Include(r => r.Items).ToListAsync(ct)).ToDictionary(r => r.Id);
        All = [.. map.Pins.Select(p => p.RackId is { } id
            ? new Shown(p, racks[id].Name, null, racks[id]) { IsMissing = DevicesIn(racks[id]).Any(d => d.Status == DeviceStatus.Missing) }
            : new Shown(p, NameOf(p.DeviceId!.Value), _topology.Devices[p.DeviceId.Value], null) { IsMissing = _topology.Devices[p.DeviceId.Value].Status == DeviceStatus.Missing, Phases = _cabling.PhasesOf(p.DeviceId.Value) })
            .Select(s => s with { Room = map.RoomAt(s.Pin.X, s.Pin.Y) }).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)];

        // What is in a rack is placed with the rack.
        var places = new Places(maps, racks.Values);
        Unplaced = [.. racks.Values.Where(r => places.Find(r.Id) is null).Select(r => new Thing(r.Id, r.Name, "Rack", $"/racks/{r.Id}", r.LocationId))
            .Concat(_topology.Devices.Values.Where(d => Places.HasPlace(d) && places.Find(d.Id) is null && places.RackOf(d.Id) is null).Select(d => new Thing(d.Id, d.Name, d.KindName, $"/devices/{d.Id}", d.LocationId)))
            .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)];
        return true;
    }
}
