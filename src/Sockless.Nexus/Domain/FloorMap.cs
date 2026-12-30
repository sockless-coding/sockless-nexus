namespace Sockless.Nexus.Domain;

/// <summary>A drawing of a floor, with pins on it.</summary>
public sealed class FloorMap
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public string Name { get; set; } = "";
    public Guid? LocationId { get; set; }

    /// <summary>Of the image, in pixels.</summary>
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>Changes with the image, so that an open page notices.</summary>
    public string ImageHash { get; set; } = "";
    public List<MapPin> Pins { get; private set; } = [];
    public List<MapRoom> Rooms { get; private set; } = [];

    /// <summary>Where outlines overlap, the smallest room.</summary>
    public MapRoom? RoomAt(double x, double y) => Rooms.Where(r => Outline.Contains(r.Corners, new(x, y))).MinBy(r => Outline.Area(r.Corners));

    public object Snapshot() => new { Name, LocationId, Width, Height, ImageHash };
}

/// <summary>Apart from the map, so that it is only loaded to be shown.</summary>
public sealed class FloorImage
{
    public Guid MapId { get; init; }
    public byte[] Content { get; set; } = [];
}

/// <summary>Where a device or a rack is. Each is in one place only.</summary>
public sealed class MapPin
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid MapId { get; set; }
    public Guid? DeviceId { get; set; }
    public Guid? RackId { get; set; }

    /// <summary>From the left and from the top, as a part of the image: 0 to 1. It stays right when the image gets another size.</summary>
    public double X { get; set; }
    public double Y { get; set; }

    public object Snapshot() => new { MapId, DeviceId, RackId, X, Y };
}

/// <summary>The outline of a room on a map. The room itself is a location, which is in one place only.</summary>
public sealed class MapRoom
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid MapId { get; set; }
    public Guid LocationId { get; set; }

    /// <summary>In order around it. Give it a new list to change it, or the change isn't noticed.</summary>
    public List<Corner> Corners { get; set; } = [];

    public object Snapshot() => new { MapId, LocationId, Corners };
}

/// <summary>What of a map to show.</summary>
public enum MapLayer { Everything, Network, Wireless, Power, SmartHome }

/// <summary>Finds devices on maps. What is in a rack is where the rack is, unless it has a pin of its own.</summary>
public sealed class Places(IReadOnlyCollection<FloorMap> maps, IReadOnlyCollection<Rack> racks)
{
    private readonly Dictionary<Guid, (FloorMap, MapPin)> _pins = maps.SelectMany(m => m.Pins.Select(p => (Of: p.DeviceId ?? p.RackId!.Value, m, p))).ToDictionary(x => x.Of, x => (x.m, x.p));
    private readonly Dictionary<Guid, Rack> _racks = racks.SelectMany(r => r.Items.Where(i => i.DeviceId is not null).Select(i => (Device: i.DeviceId!.Value, r))).ToDictionary(x => x.Device, x => x.r);

    public Rack? RackOf(Guid device) => _racks.GetValueOrDefault(device);

    /// <param name="id">Of a device or a rack.</param>
    public (FloorMap Map, MapPin Pin)? Find(Guid id) =>
        _pins.TryGetValue(id, out var own) ? own : RackOf(id) is { } rack && _pins.TryGetValue(rack.Id, out var shared) ? shared : null;

    /// <summary>Whether it is a thing of its own that stays in its place. A guest is where its host is.</summary>
    public static bool HasPlace(Device device) => device is { Status: not DeviceStatus.Retired, IsTransient: false, HostId: null, Kind: not (DeviceKind.VirtualMachine or DeviceKind.Container) };
}
