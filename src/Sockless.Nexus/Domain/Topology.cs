using System.Net.NetworkInformation;

namespace Sockless.Nexus.Domain;

/// <summary>How a connection is known, the most certain first.</summary>
public enum LinkOrigin { Entered, Lldp, Controller, ForwardingTable, Host }

public sealed record LinkEnd(Guid DeviceId, Guid? InterfaceId);

/// <param name="Device">For one that isn't direct: the device that is somewhere behind <paramref name="Uplink"/>.</param>
public sealed record Connection(LinkEnd Device, LinkEnd Uplink, LinkOrigin Origin, bool IsWireless = false, bool IsDirect = true)
{
    public LinkEnd EndOf(Guid device) => Device.DeviceId == device ? Device : Uplink;
    public LinkEnd OtherEnd(Guid device) => Device.DeviceId == device ? Uplink : Device;
}

/// <summary>
/// Works out how devices hang together, from what switches and controllers say and what people entered. Nothing of it is stored: it
/// follows from the records, like everything discovered. A port with many addresses leads to another switch, not to each of them.
/// </summary>
public sealed class Topology
{
    private sealed class PortView
    {
        public HashSet<Guid> Devices { get; } = [];
        public int Unknown { get; set; }
    }

    private readonly Dictionary<Guid, Device> _devices;
    private readonly Dictionary<LinkEnd, PortView> _ports = [];
    private readonly Dictionary<LinkEnd, LinkEnd> _neighbours = [];

    /// <summary>Where computers say they are plugged in.</summary>
    private readonly Dictionary<LinkEnd, LinkEnd> _claims = [];
    private readonly Dictionary<Guid, (Guid Uplink, bool IsWireless)> _controllers = [];
    private readonly Dictionary<Guid, Link> _entered;
    private readonly Dictionary<LinkEnd, LinkEnd> _enteredAt = [];
    private readonly HashSet<PhysicalAddress> _outside;
    private readonly List<Connection> _connections = [];
    private readonly ILookup<Guid, Connection> _byDevice;

    public IReadOnlyList<Connection> Connections => _connections;

    /// <summary>What says over LLDP that it is on a port, but isn't a known device.</summary>
    public Dictionary<Guid, string> UnknownNeighbours { get; } = [];

    public Topology(IEnumerable<Device> devices, IEnumerable<SourceRecord> records, IEnumerable<Link> links)
    {
        _devices = devices.Where(d => d.Status != DeviceStatus.Retired).ToDictionary(d => d.Id);
        _entered = links.Where(l => _devices.ContainsKey(l.DeviceId) && _devices.ContainsKey(l.UplinkId) && l.DeviceId != l.UplinkId).ToDictionary(l => l.DeviceId);
        foreach (var link in _entered.Values)
            if (link.UplinkInterfaceId is not null)
                _enteredAt.TryAdd(new(link.UplinkId, link.UplinkInterfaceId), new(link.DeviceId, link.InterfaceId));
        List<SourceRecord> live = [.. records.Where(r => r is { MissingSince: null, DeviceId: not null } && _devices.ContainsKey(r.DeviceId.Value))];
        _outside = Outside(_devices.Values, live);
        Read(live);

        foreach (var (port, neighbour) in _neighbours)
            Add(new(neighbour, port, LinkOrigin.Lldp));
        foreach (var port in _ports.Keys)
            if (DirectlyOn(port) is { } device && IsInfrastructure(device) && !_enteredAt.ContainsKey(port))
                Add(new(new(device, null), port, LinkOrigin.ForwardingTable));
        foreach (var link in _entered.Values)
            Add(new(new(link.DeviceId, link.InterfaceId), new(link.UplinkId, link.UplinkInterfaceId), LinkOrigin.Entered));
        foreach (var device in _devices.Keys.Order())
            if (HostOf(device) == device && !_entered.ContainsKey(device) && Observe(device) is { } seen && (seen.IsDirect || !_connections.Exists(c => c.Device.DeviceId == device || c.Uplink.DeviceId == device)))
                Add(seen);
        // Last, and only on ports of which nothing else is known: a computer can say anything about itself.
        foreach (var (host, port) in _claims.OrderBy(c => c.Key.DeviceId).ThenBy(c => c.Key.InterfaceId))
            if (!_connections.Exists(c => (c.Device.InterfaceId is not null && (c.Device == port || c.Device == host)) || (c.Uplink.InterfaceId is not null && (c.Uplink == port || c.Uplink == host))))
                Add(new(host, port, LinkOrigin.Host));
        _byDevice = _connections.SelectMany(c => new[] { (c.Device.DeviceId, c), (c.Uplink.DeviceId, c) }).ToLookup(x => x.DeviceId, x => x.c);
    }

    /// <summary>
    /// The addresses behind ports that lead to the internet: equipment of the provider, and of its other customers. One that the same
    /// switch also sees on another port is inside. Other switches may see them too, on the way to that port.
    /// </summary>
    public static HashSet<PhysicalAddress> Outside(IEnumerable<Device> devices, IEnumerable<SourceRecord> records)
    {
        var marked = devices.Where(d => d.Status != DeviceStatus.Retired && d.Interfaces.Exists(i => i.LeadsToInternet)).ToDictionary(d => d.Id);
        var outside = new HashSet<PhysicalAddress>();
        foreach (var same in records.Where(r => r is { MissingSince: null, DeviceId: not null } && marked.ContainsKey(r.DeviceId.Value)).GroupBy(r => r.DeviceId!.Value))
        {
            var device = marked[same.Key];
            var ports = same.SelectMany(r => r.Facts.Interfaces).Where(f => f.Behind.Count > 0).ToLookup(f => Find(device, f) is { } id && device.Interfaces.Exists(i => i.Id == id && i.LeadsToInternet), f => f.Behind);
            outside.UnionWith(ports[true].SelectMany(b => b).Select(b => b.Mac).Except(ports[false].SelectMany(b => b).Select(b => b.Mac)));
        }
        return outside;
    }

    /// <summary>A virtual machine is where its host is. Its address shows up on the port of the host.</summary>
    public Guid HostOf(Guid device)
    {
        for (var i = 0; i < 10 && _devices.GetValueOrDefault(device)?.HostId is { } host && _devices.ContainsKey(host); i++)
            device = host;
        return device;
    }

    public IEnumerable<Connection> Of(Guid device) => _byDevice[device].OrderBy(c => c.Origin).ThenBy(c => !c.IsDirect);
    public IEnumerable<Connection> On(Guid device, Guid port) => Of(device).Where(c => c.EndOf(device).InterfaceId == port);

    /// <summary>What is seen of a device that a person says is plugged in elsewhere. Null when both can be true.</summary>
    public Connection? Contradiction(Guid device)
    {
        if (!_entered.TryGetValue(device, out var entered) || Observe(device) is not { } seen)
            return null;
        var (switchId, port) = seen.Uplink;
        if (switchId == entered.UplinkId)
            return port is null || entered.UplinkInterfaceId is null || port == entered.UplinkInterfaceId ? null : seen;
        // Seen further up is no contradiction, as long as it is on the way there.
        return Path(entered.UplinkId, switchId, without: device) is [.., var last]
            ? last.EndOf(switchId).InterfaceId is { } on && port is not null && on != port ? seen : null
            : seen.IsWireless ? seen : null;
    }

    /// <summary>The connections from one device to another. Null when the way isn't known, empty when they are at the same place.</summary>
    public List<Connection>? Path(Guid from, Guid to, Guid? without = null)
    {
        (from, to) = (HostOf(from), HostOf(to));
        var via = new Dictionary<Guid, Connection?> { [from] = null };
        var queue = new Queue<Guid>([from]);
        while (queue.TryDequeue(out var at) && at != to)
            foreach (var connection in _byDevice is null ? [] : _byDevice[at])
                // What only the computer itself says can start or end a way, but not lead through that computer.
                if (connection.OtherEnd(at).DeviceId is var next && next != without && (connection.Origin != LinkOrigin.Host || connection.Device.DeviceId == from || connection.Device.DeviceId == to) && via.TryAdd(next, connection))
                    queue.Enqueue(next);
        if (!via.ContainsKey(to))
            return null;
        List<Connection> path = [];
        for (var at = to; via[at] is { } connection; at = connection.OtherEnd(at).DeviceId)
            path.Insert(0, connection);
        return path;
    }

    /// <summary>The router, or else whatever has the most connections.</summary>
    public Guid? Root => Top(_byDevice.Select(g => g.Key));

    /// <summary>The one of these that the others hang from.</summary>
    public Guid? Top(IEnumerable<Guid> devices) => devices.Where(_devices.ContainsKey).OrderBy(d => _devices[d].Kind != DeviceKind.Router).ThenBy(d => !IsInfrastructure(d)).ThenByDescending(d => _byDevice[d].Count()).ThenBy(d => d).Select(d => (Guid?)d).FirstOrDefault();

    private void Read(List<SourceRecord> records)
    {
        var owners = _devices.Values.SelectMany(d => d.Interfaces.Where(i => i.Mac is not null && !MacAddress.IsShared(i.Mac)).Select(i => (Mac: i.Mac!, d.Id))).Distinct()
            .GroupBy(x => x.Mac).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Id);
        var keys = records.ToDictionary(r => (r.SourceId, r.Key), r => r.DeviceId!.Value);
        foreach (var record in records.OrderBy(r => r.SourceId).ThenBy(r => r.Key, StringComparer.Ordinal))
        {
            var device = _devices[record.DeviceId!.Value];
            if (record.Facts.UplinkKey is { } uplinkKey && keys.TryGetValue((record.SourceId, uplinkKey), out var uplink) && uplink != device.Id)
                _controllers.TryAdd(HostOf(device.Id), (uplink, record.Facts.IsWireless));
            if (!IsInfrastructure(device.Id))
                foreach (var fact in record.Facts.Interfaces)
                    foreach (var neighbour in fact.PluggedInto)
                        if (Find(device, fact) is { } own && OwnerOf(neighbour, owners) is { } other && _devices[other].Kind == DeviceKind.Switch
                            && _devices[other].Interfaces.Find(i => Is(i, neighbour.Port) || Is(i, neighbour.PortDescription)) is { } on)
                            _claims.TryAdd(new(HostOf(device.Id), own), new(other, on.Id));
            foreach (var fact in record.Facts.Interfaces.Where(f => f.Behind.Count + f.Neighbours.Count > 0))
                if (Find(device, fact) is { } port)
                    ReadPort(new(device.Id, port), fact, owners);
        }
    }

    private void ReadPort(LinkEnd port, InterfaceFact fact, Dictionary<PhysicalAddress, Guid> owners)
    {
        if (!_ports.TryGetValue(port, out var view))
            _ports[port] = view = new();
        var isInternet = _devices[port.DeviceId].Interfaces.Exists(i => i.Id == port.InterfaceId && i.LeadsToInternet);
        foreach (var seen in fact.Behind.Where(b => !isInternet && !_outside.Contains(b.Mac)))
            if (!owners.TryGetValue(seen.Mac, out var owner))
                view.Unknown += MacAddress.IsShared(seen.Mac) ? 0 : 1;
            else if (HostOf(owner) is var host && host != port.DeviceId)
                view.Devices.Add(host);
        foreach (var neighbour in fact.Neighbours)
            if (OwnerOf(neighbour, owners) is { } host && host != port.DeviceId)
            {
                var own = _devices[host].Interfaces.Find(i => Is(i, neighbour.Port) || Is(i, neighbour.PortDescription));
                _neighbours.TryAdd(port, new(host, own?.Id));
                view.Devices.Add(host);
            }
            else if ((neighbour.Name ?? neighbour.Chassis) is { } name)
                UnknownNeighbours.TryAdd(port.InterfaceId!.Value, name);
    }

    private static bool Is(NetworkInterface item, string? text) => text is not null && (item.Name.Equals(text, StringComparison.OrdinalIgnoreCase) || (item.Mac is not null && item.Mac.Equals(MacAddress.Parse(text))));

    private Guid? OwnerOf(NeighbourFact neighbour, Dictionary<PhysicalAddress, Guid> owners) =>
        MacAddress.Parse(neighbour.Chassis) is { } chassis && owners.TryGetValue(chassis, out var owner) ? HostOf(owner) : null;

    private static Guid? Find(Device device, InterfaceFact fact) =>
        (device.Interfaces.Find(i => Equals(i.Mac, fact.Mac) && i.Name.Equals(fact.Name, StringComparison.OrdinalIgnoreCase))
            ?? device.Interfaces.Find(i => i.Name.Equals(fact.Name, StringComparison.OrdinalIgnoreCase)) ?? device.Interfaces.Find(i => fact.Mac is not null && fact.Mac.Equals(i.Mac)))?.Id;

    private bool IsInfrastructure(Guid device) => _devices[device].Kind is DeviceKind.Switch or DeviceKind.Router or DeviceKind.AccessPoint;

    /// <summary>What is plugged into a port itself. Null when that can't be told, such as for an unknown switch with others behind it.</summary>
    private Guid? DirectlyOn(LinkEnd port)
    {
        if (_enteredAt.TryGetValue(port, out var entered))
            return entered.DeviceId;
        if (_neighbours.TryGetValue(port, out var neighbour))
            return neighbour.DeviceId;
        var view = _ports[port];
        if (view is { Devices.Count: 1, Unknown: 0 })
            return view.Devices.Single();
        // A router alone doesn't explain the others: it doesn't pass on what is on this side of it.
        var between = view.Devices.Where(d => _devices[d].Kind is DeviceKind.Switch or DeviceKind.AccessPoint).ToList();
        if (between.Count > 1)
        {
            // The nearest of several switches is the one that sees this one, and none of the others in between.
            var nearest = between.Where(d => _ports.Any(p => p.Key.DeviceId == d && p.Value.Devices.Contains(port.DeviceId) && !between.Any(other => other != d && p.Value.Devices.Contains(other)))).ToList();
            between = nearest.Count == 1 ? nearest : [.. between.Where(d => !_controllers.TryGetValue(d, out var above) || !between.Contains(above.Uplink))];
        }
        return between.Count == 1 ? between[0] : null;
    }

    /// <summary>The best that sources say about where a device is, whatever a person entered.</summary>
    private Connection? Observe(Guid device)
    {
        var end = new LinkEnd(device, null);
        foreach (var (port, neighbour) in _neighbours)
            if (neighbour.DeviceId == device)
                return new(neighbour, port, LinkOrigin.Lldp);
        var hasController = _controllers.TryGetValue(device, out var controller);
        if (hasController && controller.IsWireless)
            return new(end, new(controller.Uplink, null), LinkOrigin.Controller, IsWireless: true);

        // Every switch on the way sees it. The nearest one has the fewest others on the same port.
        var ports = _ports.Where(p => p.Value.Devices.Contains(device)).OrderBy(p => p.Value.Devices.Count + p.Value.Unknown).ThenBy(p => p.Key.InterfaceId).Select(p => p.Key).ToList();
        if (ports.Find(p => DirectlyOn(p) == device) is { } direct)
            return new(end, direct, LinkOrigin.ForwardingTable);
        if (hasController)
            return new(end, new(controller.Uplink, null), LinkOrigin.Controller);
        if (ports is not [var nearest, ..])
            return null;
        return DirectlyOn(nearest) is { } between && _devices[between].Kind == DeviceKind.Switch
            ? new(end, new(between, null), LinkOrigin.ForwardingTable, IsDirect: false)
            : new(end, nearest, LinkOrigin.ForwardingTable, IsDirect: false);
    }

    /// <summary>The same cable is often seen from both of its ends.</summary>
    private void Add(Connection connection)
    {
        var (a, b) = (connection.Device, connection.Uplink);
        if (a.DeviceId == b.DeviceId)
            return;
        static bool Fits(LinkEnd x, LinkEnd y) => x.InterfaceId is null || y.InterfaceId is null || x.InterfaceId == y.InterfaceId;
        static LinkEnd Join(LinkEnd x, LinkEnd y) => x.InterfaceId is null ? y : x;
        for (var i = 0; i < _connections.Count; i++)
        {
            var known = _connections[i];
            var (same, turned) = (known.Device.DeviceId == a.DeviceId && known.Uplink.DeviceId == b.DeviceId, known.Device.DeviceId == b.DeviceId && known.Uplink.DeviceId == a.DeviceId);
            var (x, y) = turned ? (b, a) : (a, b);
            if (!(same || turned) || !Fits(known.Device, x) || !Fits(known.Uplink, y))
                continue;
            _connections[i] = known with { Device = Join(known.Device, x), Uplink = Join(known.Uplink, y), Origin = known.Origin < connection.Origin ? known.Origin : connection.Origin, IsDirect = known.IsDirect || connection.IsDirect, IsWireless = known.IsWireless || connection.IsWireless };
            return;
        }
        _connections.Add(connection);
    }
}
