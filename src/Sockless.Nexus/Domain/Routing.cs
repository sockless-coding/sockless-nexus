using System.Net;

namespace Sockless.Nexus.Domain;

/// <summary>
/// How networks hang together: which router leads to the internet, which one serves each network, and what is in it. This is about
/// addresses, where <see cref="Topology"/> is about cables, so a firewall in a virtual machine is a router like any other. Nothing of
/// it is stored.
/// </summary>
public sealed class Routing
{
    /// <param name="Text">How it is known what it is in this network: its address, or the port that it is on.</param>
    public sealed record Member(Device Device, string Text);

    /// <summary>One network: a VLAN, or a range without one. Its IPv4 and IPv6 ranges belong together.</summary>
    /// <param name="Networks">The one to name it after comes first.</param>
    /// <param name="Port">The interface of the router in it.</param>
    /// <param name="Members">Without the router itself, and without phones that make up an address.</param>
    /// <param name="IsUpstream">On the side of the internet.</param>
    public sealed record Segment(List<Network> Networks, Device? Router, string? Port, List<Member> Members, int Phones, bool IsUpstream)
    {
        public Network First => Networks[0];
        public string Range => string.Join(", ", [.. First.VlanId is { } vlan ? [$"VLAN {vlan}"] : (string[])[], .. Networks.Select(n => n.Prefix?.ToString()).OfType<string>()]);
    }

    /// <param name="Text">How that is known, such as the interface.</param>
    public sealed record WayOut(Device Router, string Text);

    /// <summary>The routers with the internet on one side. The first one is where a drawing starts.</summary>
    public List<WayOut> Internet { get; }
    public List<Segment> Segments { get; } = [];

    /// <summary>How many devices are in none of the networks, as far as it is known.</summary>
    public int Elsewhere { get; }

    /// <param name="earlier">Addresses that something else has now.</param>
    public Routing(IEnumerable<Device> devices, IEnumerable<SourceRecord> records, IEnumerable<Network> networks, Topology topology, IReadOnlySet<Guid> earlier)
    {
        var all = devices.Where(d => d.Status != DeviceStatus.Retired).OrderBy(d => d.Id).ToDictionary(d => d.Id);
        var facts = records.Where(r => r is { MissingSince: null, DeviceId: not null } && all.ContainsKey(r.DeviceId.Value)).ToLookup(r => r.DeviceId!.Value, r => r.Facts);
        // The hypervisor of a firewall calls it a virtual machine, and it is a router all the same.
        var routers = all.Values.Where(d => d.Kind == DeviceKind.Router || facts[d.Id].Any(f => f.Kind == DeviceKind.Router)).ToList();
        var addresses = (from d in all.Values from i in d.Interfaces from a in i.Addresses where !earlier.Contains(a.Id) select (Device: d, Interface: i, a.Ip)).ToList();
        var byIp = addresses.ToLookup(a => a.Ip);
        var upstream = routers.ToDictionary(r => r.Id, r => facts[r.Id].SelectMany(f => f.Interfaces).Where(i => i.IsUpstream).DistinctBy(i => i.Name).ToList());

        var direct = topology.Connections.Where(c => c is { IsDirect: true, IsWireless: false }).ToList();
        var placed = new HashSet<Guid>();
        List<(Segment Segment, int? Vlan)> found = [];
        foreach (var group in Group(networks))
        {
            var inside = addresses.Where(a => group.Exists(n => n.Contains(a.Ip))).ToList();
            var gateways = group.Select(n => n.Gateway).OfType<IPAddress>().SelectMany(ip => byIp[ip]).Select(a => a.Device).Distinct().Take(2).ToList();
            var candidates = routers.Where(r => inside.Exists(a => a.Device == r)).ToList();
            var router = gateways is [var only] ? only : candidates is [var single] ? single : candidates.Find(r => upstream[r.Id].Count > 0);
            var isUpstream = router is not null && upstream[router.Id].SelectMany(i => i.Addresses).Any(a => group.Exists(n => n.Contains(a.Ip)));
            placed.UnionWith(inside.Select(a => a.Device.Id));
            found.Add((new(group, router, inside.Find(a => a.Device == router).Interface?.Name,
                [.. inside.Where(a => a.Device != router && !a.Device.IsTransient).GroupBy(a => a.Device).Select(g => new Member(g.Key, string.Join(", ", g.Select(a => a.Ip).Distinct().OrderBy(Network.SortKey).Take(2))))],
                inside.Where(a => a.Device.IsTransient).Select(a => a.Device.Id).Distinct().Count(), isUpstream), group.Find(n => n.VlanId is not null)?.VlanId));
        }

        // Without an address, the VLAN of its port says where it is.
        var ports = all.Values.SelectMany(d => d.Interfaces).ToDictionary(i => i.Id);
        foreach (var connection in direct)
            if (all.GetValueOrDefault(connection.Device.DeviceId) is { IsTransient: false, Kind: not (DeviceKind.Switch or DeviceKind.Router or DeviceKind.AccessPoint) } device && !placed.Contains(device.Id)
                && connection.Uplink.InterfaceId is { } id && ports.GetValueOrDefault(id) is { UntaggedVlan: { } vlan } port && found.Where(f => f.Vlan == vlan).Take(2).ToList() is [var (segment, _)])
            {
                placed.Add(device.Id);
                segment.Members.Add(new(device, $"by its port, {port.Name}"));
            }

        Segments = [.. found.Select(f => f.Segment).OrderBy(s => s.IsUpstream).ThenBy(s => s.First.VlanId ?? 0).ThenBy(s => s.First.Prefix is { } p ? Network.SortKey(p.BaseAddress) : 0).ThenBy(s => s.First.Name, StringComparer.CurrentCultureIgnoreCase)];
        Elsewhere = all.Values.Count(d => !d.IsTransient && !placed.Contains(d.Id) && !Cabling.NeedsNoNetwork(d.Kind));

        // One whose upstream side is a network of another router is behind that one.
        bool IsBehind(Device router) => Segments.Exists(s => s.Router is not null && s.Router != router && upstream[router.Id].SelectMany(i => i.Addresses).Any(a => s.Networks.Exists(n => n.Contains(a.Ip))));
        Internet = [.. routers.Where(r => upstream[r.Id].Count > 0 && !IsBehind(r)).OrderBy(r => r.Status == DeviceStatus.Missing).ThenByDescending(r => Segments.Count(s => s.Router == r)).ThenBy(r => r.Id)
            .Select(r => new WayOut(r, "through " + string.Join(", ", upstream[r.Id].Select(i => i.Name).OfType<string>())))];
        if (Internet.Count == 0 && routers is [var last])
            Internet.Add(new(last, "the only router"));
    }

    /// <summary>What a firewall calls LAN has an IPv4 and an IPv6 range, and a switch knows the same VLAN without any.</summary>
    private static List<List<Network>> Group(IEnumerable<Network> networks)
    {
        List<List<Network>> groups = [];
        foreach (var same in networks.GroupBy(n => n.VlanId is { } vlan ? $"vlan {vlan}" : n.SourceId is { } source ? $"{source} {n.Name}" : $"{n.Id}"))
        {
            var ordered = same.OrderBy(n => n.Prefix is null).ThenBy(n => n.Prefix?.BaseAddress.AddressFamily).ThenBy(n => n.Id).ToList();
            // The same number is used for two networks, such as at two sites. Nobody can tell what else belongs to which.
            if (ordered.Count(n => n.Prefix?.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) > 1)
                groups.AddRange(ordered.Where(n => n.Prefix is not null).Select(n => new List<Network> { n }));
            else
                groups.Add(ordered);
        }
        return groups;
    }
}
