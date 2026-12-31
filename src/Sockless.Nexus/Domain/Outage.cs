namespace Sockless.Nexus.Domain;

public enum LossKind { Host, Power, PowerOverNetwork, Network }

/// <summary>A device that stops, or can't be reached any more.</summary>
/// <param name="Cause">What it needs, and what is gone. Not always the device that went down first.</param>
/// <param name="Step">How many others go before it.</param>
/// <param name="Batteries">The UPSs that keep it up for a while. It goes off when the last of them is empty.</param>
public sealed record Loss(Device Device, Device Cause, LossKind Kind, int Step, IReadOnlyCollection<Guid> Batteries)
{
    public bool AfterBattery => Batteries.Count > 0;
}

/// <summary>
/// Works out what else is gone when one device goes down: what runs on it, what gets its power from it, and what is only connected
/// through it. It only follows what is known, stores nothing, and changes nothing.
/// </summary>
public sealed class Outage
{
    /// <param name="IsBroken">What gives it is still on, but the cable between them isn't there.</param>
    private sealed record Supply(Guid From, LossKind Kind, bool IsBroken = false);

    private readonly Dictionary<Guid, Device> _devices;
    private readonly Topology _topology;
    private readonly Guid _down;

    /// <summary>Only a port of the device is off, and not the device.</summary>
    private readonly bool _isPort;
    private readonly Dictionary<Guid, Loss> _off = [];
    private readonly Dictionary<Guid, Loss> _cutOff = [];
    private readonly HashSet<Connection> _broken = [];

    /// <summary>What is off as well, the first to go first. Without the device itself.</summary>
    public List<Loss> Off { get; }

    /// <summary>What stays on, but no longer reaches the rest of the network.</summary>
    public List<Loss> CutOff { get; }

    /// <summary>Phones that make up an address, which are only counted.</summary>
    public int Phones { get; }

    /// <summary>What stays on, but with less power behind it.</summary>
    public List<(Device Device, int Left, int Of)> Weakened { get; } = [];

    /// <summary>Routers that are off. Without one, networks don't reach each other or the internet.</summary>
    public List<Device> Routers { get; }

    /// <summary>In use, without a known place in the network. It may be affected without this saying so.</summary>
    public List<Device> Unplaced { get; }

    public bool IsGone(Guid device) => IsOff(device) || _cutOff.ContainsKey(device);

    /// <param name="stopped">Virtual machines that are shut down already.</param>
    /// <param name="port">Only this port goes off, with the power that it gives.</param>
    public Outage(Device down, IEnumerable<Device> devices, Topology topology, IReadOnlyCollection<Cable> cables, IReadOnlySet<Guid> stopped, Guid? port = null)
    {
        _devices = devices.Where(d => d.Status != DeviceStatus.Retired).ToDictionary(d => d.Id);
        (_topology, _down, _isPort) = (topology, down.Id, port is not null);
        if (port is { } off)
            _broken.UnionWith(topology.On(down.Id, off));
        else if (Cabling.IsPassive(down.Kind))
            Break(new(_devices, cables));

        var supplies = Supplies(cables);
        SwitchOff(supplies);
        foreach (var part in Parts())
            CutOffIn(part);
        foreach (var guest in _devices.Values.Where(d => d.HostId is not null && !IsOff(d.Id)))
            if (_topology.HostOf(guest.Id) is var host && host != guest.Id && _cutOff.TryGetValue(host, out var loss))
                _cutOff.TryAdd(guest.Id, loss with { Device = guest });

        bool IsUsed(Device device) => device.Status == DeviceStatus.Active && !stopped.Contains(device.Id);
        Off = Sort(_off.Values);
        CutOff = Sort(_cutOff.Values);
        Phones = _off.Values.Concat(_cutOff.Values).Count(l => l.Device.IsTransient && IsUsed(l.Device));
        Routers = [.. _devices.Values.Where(d => IsOff(d.Id) && d.Kind == DeviceKind.Router && IsUsed(d))];
        foreach (var (id, from) in supplies.OrderBy(s => _devices[s.Key].Name, StringComparer.CurrentCultureIgnoreCase))
            if (!IsOff(id) && IsUsed(_devices[id]) && from.Count(s => !IsOut(s)) is var left && left < from.Count)
                Weakened.Add((_devices[id], left, from.Count));
        Unplaced = [.. _devices.Values.Where(d => IsUsed(d) && d is { IsTransient: false, HostId: null } && !IsGone(d.Id) && !Cabling.NeedsNoNetwork(d.Kind) && !topology.Of(d.Id).Any())
            .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];

        List<Loss> Sort(IEnumerable<Loss> all) => [.. all.Where(l => IsUsed(l.Device) && !l.Device.IsTransient).OrderBy(l => l.Step).ThenBy(l => l.Device.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>
    /// Everything that something else may need. The others are the many at the end of a cable, for which there is nothing to work out.
    /// </summary>
    public static HashSet<Guid> Needed(IEnumerable<Device> devices, Topology topology, IEnumerable<Cable> cables) =>
    [
        .. devices.Where(d => d.Kind is DeviceKind.Router or DeviceKind.Switch or DeviceKind.AccessPoint || Cabling.IsPassive(d.Kind)).Select(d => d.Id),
        .. devices.Where(d => d.Status != DeviceStatus.Retired).Select(d => d.HostId).OfType<Guid>(),
        .. cables.Where(c => c.Kind == CableKind.Power).Select(c => c.ToId),
        .. topology.Connections.Select(c => c.Uplink.DeviceId),
        .. topology.Connections.Where(c => devices.Any(d => d.Id == c.Device.DeviceId && d.Interfaces.Exists(i => i.Id == c.Device.InterfaceId && i.Poe == Poe.Delivering))).Select(c => c.Device.DeviceId),
    ];

    private bool IsOff(Guid device) => (device == _down && !_isPort) || _off.ContainsKey(device);
    private bool IsOut(Supply supply) => supply.IsBroken || IsOff(supply.From);

    /// <summary>The connections that go through a patch panel or wall outlet. The topology knows nothing of those.</summary>
    private void Break(Cabling cabling)
    {
        foreach (var port in cabling.Network(_down).Select(c => (Cable: c, Port: c.FromId == _down ? c.FromInterfaceId : c.ToInterfaceId)).Where(x => x.Port is not null).GroupBy(x => x.Port))
        {
            if (port.Select(x => cabling.Follow(_down, x.Cable)[^1]).ToList() is not [var a, var b])
                continue;
            _broken.UnionWith(_topology.Of(_topology.HostOf(a.DeviceId)).Where(c => (Is(c.Device, a) && Is(c.Uplink, b)) || (Is(c.Device, b) && Is(c.Uplink, a))));
        }

        bool Is(LinkEnd known, LinkEnd cabled) => known.DeviceId == _topology.HostOf(cabled.DeviceId) && (known.InterfaceId is null || cabled.InterfaceId is null || known.InterfaceId == cabled.InterfaceId);
    }

    /// <summary>What gives each device its power, as far as it was entered or a switch says so.</summary>
    private Dictionary<Guid, List<Supply>> Supplies(IReadOnlyCollection<Cable> cables)
    {
        Dictionary<Guid, List<Supply>> supplies = [];
        foreach (var cable in cables.Where(c => c.Kind == CableKind.Power))
            Add(cable.FromId, new(cable.ToId, LossKind.Power));
        foreach (var connection in _topology.Connections.Where(c => c is { IsDirect: true, IsWireless: false }))
            foreach (var end in (LinkEnd[])[connection.Device, connection.Uplink])
                if (_devices[end.DeviceId].Interfaces.Find(i => i.Id == end.InterfaceId)?.Poe == Poe.Delivering)
                    Add(connection.OtherEnd(end.DeviceId).DeviceId, new(_broken.Contains(connection) ? _down : end.DeviceId, LossKind.PowerOverNetwork, _broken.Contains(connection)));
        return supplies;

        void Add(Guid device, Supply supply)
        {
            if (!_devices.ContainsKey(device) || !_devices.ContainsKey(supply.From))
                return;
            if (!supplies.TryGetValue(device, out var all))
                supplies[device] = all = [];
            all.Add(supply);
        }
    }

    /// <summary>Step by step, so that something with two supplies goes when the last of them does.</summary>
    private void SwitchOff(Dictionary<Guid, List<Supply>> supplies)
    {
        for (var step = 1; ; step++)
        {
            List<Loss> next = [];
            foreach (var device in _devices.Values.Where(d => !IsOff(d.Id)))
                if (device.HostId is { } host && IsOff(host) && _devices.TryGetValue(host, out var runsOn))
                    next.Add(new(device, runsOn, LossKind.Host, step, Batteries(host)));
                else if (supplies.TryGetValue(device.Id, out var all) && all.TrueForAll(IsOut))
                {
                    var last = all.OrderByDescending(s => IsLater(s.From)).ThenByDescending(s => _off.GetValueOrDefault(s.From)?.Step ?? 0).First();
                    next.Add(new(device, _devices[last.From], last.Kind, step, device.Kind == DeviceKind.Ups ? [device.Id] : [.. all.SelectMany(s => Batteries(s.From)).Distinct()]));
                }
            if (next.Count == 0)
                return;
            foreach (var loss in next)
                _off.Add(loss.Device.Id, loss);
        }
    }

    private IReadOnlyCollection<Guid> Batteries(Guid device) => _off.GetValueOrDefault(device)?.Batteries ?? [];
    private bool IsLater(Guid device) => Batteries(device).Count > 0;

    /// <summary>
    /// Something passes on what others send when it is made for that, or when others are plugged into it. A server with a cable in two
    /// switches is no way between them.
    /// </summary>
    private bool Passes(Guid device) => _devices[device].Kind is DeviceKind.Router or DeviceKind.Switch or DeviceKind.AccessPoint
        || _topology.Of(device).Any(c => c.Uplink.DeviceId == device && c.Origin != LinkOrigin.Host);

    /// <summary>Everything that can be reached from a device, each with the one before it on the way.</summary>
    private Dictionary<Guid, Guid?> Reach(Guid from, bool isAfter)
    {
        var via = new Dictionary<Guid, Guid?> { [from] = null };
        var queue = new Queue<Guid>([from]);
        while (queue.TryDequeue(out var at))
            if (at == from || Passes(at))
                foreach (var connection in _topology.Of(at))
                    if (connection.OtherEnd(at).DeviceId is var next && !(isAfter && (IsOff(next) || _broken.Contains(connection))) && via.TryAdd(next, at))
                        queue.Enqueue(next);
        return via;
    }

    /// <summary>The parts of the network that Nexus knows no connection between, each from its top down.</summary>
    private List<(Guid Top, Dictionary<Guid, Guid?> Via)> Parts()
    {
        List<(Guid, Dictionary<Guid, Guid?>)> parts = [];
        var left = _topology.Connections.SelectMany(c => (Guid[])[c.Device.DeviceId, c.Uplink.DeviceId]).ToHashSet();
        while (_topology.Top(left) is { } top)
        {
            var via = Reach(top, isAfter: false);
            left.ExceptWith(via.Keys);
            parts.Add((top, via));
        }
        return parts;
    }

    private void CutOffIn((Guid Top, Dictionary<Guid, Guid?> Via) part)
    {
        if (_broken.Count == 0 && !part.Via.Keys.Any(IsOff))
            return;
        // Without its top, what is left of the network is the largest piece that still has a switch or router.
        var rest = !IsOff(part.Top) ? Reach(part.Top, isAfter: true)
            : part.Via.Keys.Where(d => !IsOff(d) && _devices[d].Kind is DeviceKind.Router or DeviceKind.Switch).Order().Select(d => Reach(d, isAfter: true)).MaxBy(r => r.Count) ?? [];
        foreach (var id in part.Via.Keys.Where(d => !IsOff(d) && !rest.ContainsKey(d)))
        {
            // The first on the way up that is gone. When all are still there, a cable between them is.
            var cause = _down;
            for (var at = part.Via[id]; at is { } above && !rest.ContainsKey(above); at = part.Via[above])
                if (IsOff(above))
                {
                    cause = above;
                    break;
                }
            _cutOff.TryAdd(id, new(_devices[id], _devices[cause], LossKind.Network, (_off.GetValueOrDefault(cause)?.Step ?? 0) + 1, Batteries(cause)));
        }
    }
}
