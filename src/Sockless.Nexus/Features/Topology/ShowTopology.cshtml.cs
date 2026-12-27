using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Topology;

/// <summary>How everything hangs together, as a tree from the router down, and the same as a table.</summary>
[Authorize(Capabilities.View)]
public sealed class ShowTopologyModel(TopologyReader reader) : PageModel
{
    public sealed record Node(Device Device, string How, List<Node> Children, int Phones);
    public sealed record Row(Device Device, string? Port, Device Uplink, string? UplinkPort, Connection Connection);

    public List<Node> Trees { get; } = [];
    public List<Row> Rows { get; private set; } = [];
    public List<Device> Unplaced { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var (topology, devices, _) = await reader.ReadAsync(ct);
        string? Port(LinkEnd end) => devices[end.DeviceId].Interfaces.Find(i => i.Id == end.InterfaceId)?.Name;

        var placed = new HashSet<Guid>();
        var guests = devices.Values.Where(d => d.Status != DeviceStatus.Retired && d.HostId is not null).ToLookup(d => d.HostId!.Value);
        var roots = topology.Connections.SelectMany(c => new[] { c.Device.DeviceId, c.Uplink.DeviceId }).Distinct()
            .OrderBy(id => id != topology.Root).ThenBy(id => devices[id].Kind is not (DeviceKind.Router or DeviceKind.Switch or DeviceKind.AccessPoint)).ThenByDescending(id => topology.Of(id).Count()).ThenBy(id => id).ToList();
        foreach (var root in roots)
            if (placed.Add(root))
                Trees.Add(Grow(root, ""));

        Rows = [.. from c in topology.Connections
                   let row = new Row(devices[c.Device.DeviceId], Port(c.Device), devices[c.Uplink.DeviceId], Port(c.Uplink), c)
                   where !row.Device.IsTransient
                   orderby row.Uplink.Name, Labels.SortKey(row.UplinkPort ?? ""), row.Device.Name
                   select row];
        Unplaced = [.. devices.Values.Where(d => d is { IsTransient: false, Status: DeviceStatus.Active, HostId: null } && !placed.Contains(d.Id)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];

        // Level by level, so that everything hangs at the shortest way from the root, also when there is a ring.
        Node Grow(Guid root, string how)
        {
            var below = new Dictionary<Guid, List<(Guid Id, string How)>>();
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
                        below[at].Add((connection.OtherEnd(at).DeviceId, $"{text}, {connection.Origin.Label()}"));
                        queue.Enqueue(connection.OtherEnd(at).DeviceId);
                    }
            }
            return Build(root, how);

            Node Build(Guid id, string text)
            {
                var children = below[id].Where(c => !devices[c.Id].IsTransient).Select(c => Build(c.Id, c.How)).ToList();
                children.AddRange(guests[id].Where(g => placed.Add(g.Id)).Select(g => new Node(g, "runs here", [.. guests[g.Id].Where(x => placed.Add(x.Id)).Select(x => new Node(x, "runs here", [], 0))], 0)));
                return new(devices[id], text, [.. children.OrderBy(c => c.How == "runs here").ThenBy(c => Labels.SortKey(c.How), StringComparer.Ordinal).ThenBy(c => c.Device.Name, StringComparer.CurrentCultureIgnoreCase)], below[id].Count(c => devices[c.Id].IsTransient));
            }
        }
    }
}
