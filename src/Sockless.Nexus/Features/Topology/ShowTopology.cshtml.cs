using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Topology;

/// <summary>The ways to look at the topology. One at a time.</summary>
public enum TopologyView { Map, Networks, Tree, Table, Unplaced }

/// <summary>
/// How everything hangs together, from the internet and the router down: as a map, and the same as a tree and as a table. Another map
/// shows the networks, where it is about addresses and not about cables.
/// </summary>
[Authorize(Capabilities.View)]
public sealed class ShowTopologyModel(NexusDbContext db, TopologyReader reader) : PageModel
{
    private const string GuestText = "runs here", HostText = "what it runs on";

    /// <param name="Via">What connects it to its parent. Null for the root, and for what runs on its parent.</param>
    public sealed record Node(Device Device, string How, List<Node> Children, int Phones, Connection? Via = null)
    {
        public bool RunsHere => How == GuestText;

        /// <summary>The machine below a router that is virtual. Upside down, because everything else hangs from the router.</summary>
        public bool IsHost => How == HostText;
    }

    public sealed record Row(Device Device, string? Port, Device Uplink, string? UplinkPort, Connection Connection, string Vlans);

    [BindProperty(SupportsGet = true)] public TopologyView View { get; set; }

    /// <summary>Only draws what others hang from, and counts the rest.</summary>
    [BindProperty(SupportsGet = true)] public bool Backbone { get; set; }

    public TopologyMap Map { get; private set; } = null!;
    public Routing Routing { get; private set; } = null!;

    /// <summary>Null when another view is shown.</summary>
    public NetworkMap? Networks { get; private set; }

    /// <summary>What runs on a device, by its id.</summary>
    public ILookup<Guid, Device> Guests { get; private set; } = null!;
    public List<Node> Trees { get; } = [];
    public List<Row> Rows { get; private set; } = [];
    public List<Device> Unplaced { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var (topology, devices, records) = await reader.ReadAsync(ct);
        string? Port(LinkEnd end) => devices[end.DeviceId].Interfaces.Find(i => i.Id == end.InterfaceId)?.Name;

        var addresses = (from d in devices.Values from i in d.Interfaces from a in i.Addresses select new Networks.GetNetworkModel.Row(a, i, d)).ToList();
        var earlier = Features.Networks.GetNetworkModel.FindEarlier(addresses, await db.Sources.ToDictionaryAsync(s => s.Id, s => TimeSpan.FromMinutes(s.IntervalMinutes), ct));
        Routing = new(devices.Values, records, await db.Networks.AsNoTracking().ToListAsync(ct), topology, earlier.Select(r => r.Address.Id).ToHashSet());

        var placed = new HashSet<Guid>();
        var guests = Guests = devices.Values.Where(d => d.Status != DeviceStatus.Retired && d.HostId is not null).ToLookup(d => d.HostId!.Value);
        // The way in is the first router, also when it is a virtual machine. Then what it runs on comes next, and all else hangs from that.
        var first = Routing.Internet is [var way, ..] && topology.Connections.Count > 0 ? way.Router.Id : (Guid?)null;
        if (first is { } id && topology.HostOf(id) is var host && host != id)
        {
            placed.UnionWith([id, host]);
            Trees.Add(new(devices[id], "", [Grow(host, HostText)], 0));
        }
        else if (first is not null && !topology.Of(first.Value).Any() && placed.Add(first.Value))
            Trees.Add(Grow(first.Value, ""));
        var roots = topology.Connections.SelectMany(c => new[] { c.Device.DeviceId, c.Uplink.DeviceId }).Distinct()
            .OrderBy(id => id != (first ?? topology.Root)).ThenBy(id => devices[id].Kind is not (DeviceKind.Router or DeviceKind.Switch or DeviceKind.AccessPoint)).ThenByDescending(id => topology.Of(id).Count()).ThenBy(id => id).ToList();
        foreach (var root in roots)
            if (placed.Add(root))
                Trees.Add(Grow(root, ""));

        Map = new(Trees, topology.Connections, Backbone, first is null ? [] : Routing.Internet);
        Rows = [.. from c in topology.Connections
                   let row = new Row(devices[c.Device.DeviceId], Port(c.Device), devices[c.Uplink.DeviceId], Port(c.Uplink), c, Vlans(c))
                   where !row.Device.IsTransient
                   orderby row.Uplink.Name, Labels.SortKey(row.UplinkPort ?? ""), row.Device.Name
                   select row];
        Unplaced = [.. devices.Values.Where(d => d is { IsTransient: false, Status: DeviceStatus.Active, HostId: null } && !Cabling.NeedsNoNetwork(d.Kind) && !topology.Of(d.Id).Any()).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
        if (!Enum.IsDefined(View) || (View == TopologyView.Unplaced && Unplaced.Count == 0))
            View = TopologyView.Map;
        if (View == TopologyView.Networks)
            Networks = new(Routing);

        // Those of the port on the switch. When nobody knows them, those of the port on the other end.
        string Vlans(Connection connection) => ((LinkEnd[])[connection.Uplink, connection.Device]).Select(end => devices[end.DeviceId].Interfaces.Find(i => i.Id == end.InterfaceId))
            .Where(i => i is not null && (i.UntaggedVlan is not null || i.TaggedVlans.Count > 0))
            .Select(i => string.Join(", ", [.. i!.UntaggedVlan is { } untagged ? [$"{untagged}"] : (string[])[], .. i.TaggedVlans.Count > 0 ? [$"tagged {string.Join(", ", i.TaggedVlans)}"] : (string[])[]])).FirstOrDefault() ?? "";

        // Level by level, so that everything hangs at the shortest way from the root, also when there is a ring.
        Node Grow(Guid root, string how)
        {
            var below = new Dictionary<Guid, List<(Guid Id, string How, Connection Via)>>();
            var queue = new Queue<Guid>([root]);
            while (queue.TryDequeue(out var at))
            {
                below[at] = [];
                foreach (var connection in topology.Of(at))
                    if (placed.Add(connection.OtherEnd(at).DeviceId))
                    {
                        var text = (Port(connection.EndOf(at)), Port(connection.OtherEnd(at))) switch
                        {
                            _ when connection.IsWireless => "wireless",
                            ({ } port, _) => (connection.IsDirect ? "on " : "behind ") + port,
                            (null, { } own) => "with its " + own,
                            _ => connection.IsDirect ? "port unknown" : "behind it, port unknown",
                        };
                        below[at].Add((connection.OtherEnd(at).DeviceId, $"{text}, {connection.Origin.Label()}", connection));
                        queue.Enqueue(connection.OtherEnd(at).DeviceId);
                    }
            }
            return Build(root, how, null);

            Node Build(Guid id, string text, Connection? via)
            {
                var children = below[id].Where(c => !devices[c.Id].IsTransient).Select(c => Build(c.Id, c.How, c.Via)).ToList();
                children.AddRange(guests[id].Where(g => placed.Add(g.Id)).Select(g => new Node(g, GuestText, [.. guests[g.Id].Where(x => placed.Add(x.Id)).Select(x => new Node(x, GuestText, [], 0))], 0)));
                return new(devices[id], text, [.. children.OrderBy(c => c.RunsHere).ThenBy(c => Labels.SortKey(c.How), StringComparer.Ordinal).ThenBy(c => c.Device.Name, StringComparer.CurrentCultureIgnoreCase)], below[id].Count(c => devices[c.Id].IsTransient), via);
            }
        }
    }
}
