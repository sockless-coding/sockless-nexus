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

    /// <summary>What is not known about the paths. As long as there is anything, a change could still hit one.</summary>
    public List<string> Gaps { get; } = [];

    /// <param name="managed">Devices that Nexus signs in to, or that are managed through one it signs in to.</param>
    public ProtectedPaths(Topology topology, IReadOnlyCollection<Device> devices, IReadOnlyCollection<Network> networks, IReadOnlyCollection<Protection> protections, IReadOnlyCollection<Guid> managed)
    {
        var byId = devices.ToDictionary(d => d.Id);
        var starts = protections.Where(p => p.InterfaceId is null && byId.ContainsKey(p.DeviceId)).ToList();
        KnowsNexus = starts.Exists(p => p.IsNexus);
        foreach (var start in starts.OrderBy(p => !p.IsNexus))
            Devices.TryAdd(start.DeviceId, start.IsNexus ? "Nexus runs there." : "an Admin uses it.");
        foreach (var id in managed)
            Devices.TryAdd(id, "Nexus reaches it, or what it manages, by its address.");
        if (!KnowsNexus)
            Gaps.Add("It is not known where Nexus runs.");

        foreach (var port in protections.Where(p => p.InterfaceId is not null))
            Add(_ports, port.InterfaceId!.Value, "Protected by an Admin");
        foreach (var connection in topology.Connections.Where(c => IsBackbone(c.Device) && IsBackbone(c.Uplink)))
            foreach (var end in (LinkEnd[])[connection.Device, connection.Uplink])
                if (end.InterfaceId is { } port)
                    Add(_ports, port, "Leads to " + byId[connection.OtherEnd(end.DeviceId).DeviceId].Name);

        foreach (var start in starts)
        {
            var name = start.IsNexus ? "Nexus" : byId[start.DeviceId].Name;
            Vlan(byId[start.DeviceId], name);
            foreach (var target in managed.Where(byId.ContainsKey).Select(id => byId[id]).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (topology.Path(start.DeviceId, target.Id) is not { } path)
                {
                    Gaps.Add($"The way from {name} to {target.Name} is not known.");
                    continue;
                }
                foreach (var connection in path)
                {
                    foreach (var end in (LinkEnd[])[connection.Device, connection.Uplink])
                        if (end.InterfaceId is { } port)
                            Add(_ports, port, $"On the way from {name} to {target.Name}");
                        else if (!connection.IsWireless && byId[end.DeviceId].Kind == DeviceKind.Switch)
                            Gaps.Add($"{byId[end.DeviceId].Name} is on the way from {name} to {target.Name}, but not on which port.");
                }
            }
        }
        foreach (var id in managed)
            if (byId.TryGetValue(id, out var target))
                Vlan(target, target.Name);
        Gaps = [.. Gaps.Distinct()];

        bool IsBackbone(LinkEnd end) => byId.GetValueOrDefault(end.DeviceId)?.Kind is DeviceKind.Switch or DeviceKind.Router;

        void Vlan(Device device, string name)
        {
            foreach (var network in networks.Where(n => n.VlanId is not null && device.Interfaces.Exists(i => i.Addresses.Exists(a => n.Prefix.Contains(a.Ip)))))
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
