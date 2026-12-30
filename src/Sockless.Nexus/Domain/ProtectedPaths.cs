namespace Sockless.Nexus.Domain;

/// <summary>
/// The ports and VLANs through which Nexus and Admins reach what they manage. Changing one of them could cut off the branch that
/// everything sits on, so it is refused.
/// </summary>
public sealed class ProtectedPaths
{
    private readonly Dictionary<Guid, List<string>> _ports = [];
    private readonly Dictionary<int, List<string>> _vlans = [];

    /// <summary>Why each port is protected.</summary>
    public IReadOnlyDictionary<Guid, List<string>> Ports => _ports;
    public IReadOnlyDictionary<int, List<string>> Vlans => _vlans;

    /// <summary>Whose own address has to stay: where Nexus and Admins are, and what is managed.</summary>
    public Dictionary<Guid, string> Devices { get; } = [];
    public bool KnowsNexus { get; }

    /// <summary>
    /// Those of <see cref="Devices"/> that Nexus only reaches through something that keeps answering when they are off. Their address has
    /// to stay, but turning them off cuts nothing off.
    /// </summary>
    public HashSet<Guid> AnswerWhenOff { get; } = [];

    /// <summary>What lies between: "on the way from Nexus to the switch". Not the two ends themselves.</summary>
    public Dictionary<Guid, string> Between { get; } = [];

    /// <summary>The part of <see cref="Gaps"/> where the whole way is unknown, and not only a port of it.</summary>
    public List<string> UnknownWays { get; } = [];

    /// <summary>Protected ports with more behind them than one access point.</summary>
    private readonly HashSet<Guid> _shared = [];

    /// <summary>Only an access point needs this port. Without power for a moment, it comes back by itself.</summary>
    public bool LeadsOnlyToAccessPoint(Guid port) => _ports.ContainsKey(port) && !_shared.Contains(port);

    /// <summary>What is not known about the paths. As long as there is anything, a change could still hit one.</summary>
    public List<string> Gaps { get; } = [];

    /// <param name="managed">Devices that Nexus signs in to, or that are managed through one it signs in to.</param>
    /// <param name="answerWhenOff">Those among them that are only managed through a BMC or Intel AMT.</param>
    public ProtectedPaths(Topology topology, IReadOnlyCollection<Device> devices, IReadOnlyCollection<Network> networks, IReadOnlyCollection<Protection> protections, IReadOnlyCollection<Guid> managed, IReadOnlySet<Guid>? answerWhenOff = null)
    {
        var byId = devices.ToDictionary(d => d.Id);
        var starts = protections.Where(p => p.InterfaceId is null && byId.ContainsKey(p.DeviceId)).ToList();
        KnowsNexus = starts.Exists(p => p.IsNexus);
        foreach (var start in starts.OrderBy(p => !p.IsNexus))
            Devices.TryAdd(start.DeviceId, start.IsNexus ? "Nexus runs there." : "an Admin uses it.");
        foreach (var id in managed)
            if (Devices.TryAdd(id, "Nexus reaches it, or what it manages, by its address.") && answerWhenOff?.Contains(id) == true)
                AnswerWhenOff.Add(id);
        if (!KnowsNexus)
            Gaps.Add("It is not known where Nexus runs.");

        foreach (var port in protections.Where(p => p.InterfaceId is not null))
            AddPort(port.InterfaceId!.Value, "Protected by an Admin");
        foreach (var connection in topology.Connections.Where(c => IsBackbone(c.Device) && IsBackbone(c.Uplink)))
            foreach (var end in (LinkEnd[])[connection.Device, connection.Uplink])
                if (end.InterfaceId is { } port)
                    AddPort(port, "Leads to " + byId[connection.OtherEnd(end.DeviceId).DeviceId].Name);

        foreach (var start in starts)
        {
            var name = start.IsNexus ? "Nexus" : byId[start.DeviceId].Name;
            Vlan(byId[start.DeviceId], name);
            foreach (var target in managed.Where(byId.ContainsKey).Select(id => byId[id]).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (topology.Path(start.DeviceId, target.Id) is not { } path)
                {
                    UnknownWays.Add($"The way from {name} to {target.Name} is not known.");
                    continue;
                }
                foreach (var id in path.SelectMany(c => (Guid[])[c.Device.DeviceId, c.Uplink.DeviceId]).Where(id => id != topology.HostOf(start.DeviceId) && id != topology.HostOf(target.Id)))
                    Between.TryAdd(id, $"on the way from {name} to {target.Name}");
                foreach (var connection in path)
                {
                    var isLast = connection == path[^1] && target.Kind == DeviceKind.AccessPoint;
                    foreach (var end in (LinkEnd[])[connection.Device, connection.Uplink])
                        if (end.InterfaceId is { } port)
                            AddPort(port, $"On the way from {name} to {target.Name}", isShared: !isLast);
                        else if (!connection.IsWireless && byId[end.DeviceId].Kind == DeviceKind.Switch)
                            Gaps.Add($"{byId[end.DeviceId].Name} is on the way from {name} to {target.Name}, but not on which port.");
                }
            }
        }
        foreach (var id in managed)
            if (byId.TryGetValue(id, out var target))
                Vlan(target, target.Name);
        UnknownWays = [.. UnknownWays.Distinct()];
        Gaps = [.. Gaps.Concat(UnknownWays).Distinct()];

        void AddPort(Guid port, string reason, bool isShared = true)
        {
            Add(_ports, port, reason);
            if (isShared)
                _shared.Add(port);
        }

        bool IsBackbone(LinkEnd end) => byId.GetValueOrDefault(end.DeviceId)?.Kind is DeviceKind.Switch or DeviceKind.Router;

        void Vlan(Device device, string name)
        {
            foreach (var network in networks.Where(n => n.VlanId is not null && device.Interfaces.Exists(i => i.Addresses.Exists(a => n.Contains(a.Ip)))))
                Add(_vlans, network.VlanId!.Value, $"{name} has an address in {network.Name}");
        }
    }

    private static void Add<T>(Dictionary<T, List<string>> to, T key, string reason) where T : notnull
    {
        if (!to.TryGetValue(key, out var reasons))
            to[key] = reasons = [];
        if (!reasons.Contains(reason))
            reasons.Add(reason);
    }
}
