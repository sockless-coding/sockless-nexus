using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Topology;

/// <summary>
/// Where everything goes on the map of networks: the internet, the routers, their networks, and in a panel below each what is in it.
/// The sizes are those of <see cref="TopologyMap"/>.
/// </summary>
public sealed class NetworkMap
{
    private const int Gap = 8, Between = 24, Level = 72, Margin = 24;

    /// <param name="Href">Null for the internet, which has no page.</param>
    public sealed record Box(string Id, string? Up, string? Href, string Icon, string Name, string Text, bool IsHub, bool IsMissing, int X, int Y)
    {
        public int Width => IsHub ? TopologyMap.HubWidth : TopologyMap.LeafWidth;
        public int Height => IsHub ? TopologyMap.HubHeight : TopologyMap.LeafHeight;
    }

    /// <param name="Box">Null for a panel. Its place comes later.</param>
    private sealed record Block(int Width, Box? Box, string Title, List<Routing.Member> Leaves, List<Block> Below, string? Text = null);

    private readonly Routing _routing;
    private readonly HashSet<Guid> _placed = [];

    public List<Box> Boxes { get; } = [];
    public List<TopologyMap.Panel> Panels { get; } = [];
    public List<TopologyMap.Line> Lines { get; } = [];
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Middle => Boxes is [var first, ..] ? first.X + first.Width / 2 : 0;

    public NetworkMap(Routing routing)
    {
        _routing = routing;
        List<Block> tops = [];
        if (routing.Internet.Count > 0)
        {
            _placed.UnionWith(routing.Internet.Select(w => w.Router.Id));
            tops.Add(Hub(new("internet", null, null, "globe-alt", "Internet", "", true, false, 0, 0), [.. routing.Internet.Select(w => RouterOf(w.Router, w.Text))]));
        }
        // Routers without a known way to the internet, those that are in no network of another one first.
        foreach (var router in routing.Segments.Select(s => s.Router).OfType<Device>().Distinct().OrderBy(r => routing.Segments.Exists(s => s.Members.Exists(m => m.Device == r))))
            if (_placed.Add(router.Id))
                tops.Add(RouterOf(router, null));
        tops.AddRange(routing.Segments.Where(s => s.Router is null).Select(SegmentOf));

        var x = Margin;
        foreach (var top in tops)
        {
            Place(top, x, Margin, null);
            x += top.Width + Between * 2;
        }
    }

    private static Block Hub(Box box, List<Block> below, string? text = null) => new(Math.Max(TopologyMap.HubWidth, WidthOf(below)), box, "", [], below, text);

    private Block RouterOf(Device router, string? text) =>
        Hub(new($"{router.Id}", null, $"/devices/{router.Id}", router.KindIcon, router.Name, router.IsVirtual ? "Router in a virtual machine" : router.KindName, true, router.Status == DeviceStatus.Missing, 0, 0),
            [.. _routing.Segments.Where(s => s.Router == router).Select(SegmentOf)], text);

    private Block SegmentOf(Routing.Segment segment)
    {
        // A router in this network with networks of its own hangs below it.
        var routers = segment.Members.Where(m => _routing.Segments.Exists(s => s.Router == m.Device) && _placed.Add(m.Device.Id)).ToList();
        var leaves = segment.Members.Except(routers).OrderBy(m => Labels.SortKey(m.Device.Name), StringComparer.CurrentCulture).ToList();
        List<Block> below = [];
        if (leaves.Count > 0)
            below.Add(new(TopologyMap.Columns(leaves.Count) * (TopologyMap.LeafWidth + Gap) + Gap, null, $"In this network: {leaves.Count}", leaves, []));
        if (segment.Phones > 0)
            below.Add(new(TopologyMap.LeafWidth + Gap * 2, null, $"Made-up addresses: {segment.Phones}", [], []));
        below.AddRange(routers.Select(r => RouterOf(r.Device, r.Text)));
        var network = segment.First;
        return Hub(new($"{network.Id}", null, $"/networks/{network.Id}", "share", network.Name, (segment.IsUpstream ? "Internet side, " : "") + segment.Range, true, false, 0, 0), below, segment.Port);
    }

    private static int WidthOf(List<Block> blocks) => blocks.Sum(b => b.Width) + Math.Max(0, blocks.Count - 1) * Between;

    private void Place(Block block, int x, int y, Box? up)
    {
        var middle = x + block.Width / 2;
        var bottom = y + TopologyMap.HubHeight;
        if (block.Box is { } hub)
        {
            var box = hub with { Up = up?.Id, X = middle - TopologyMap.HubWidth / 2, Y = y };
            Boxes.Add(box);
            if (up is not null)
                Lines.Add(new(box.Id, "cable", TopologyMap.PathTo(up.X, up.Y, middle, y), block.Text, middle + 8, y - 12));
            var left = middle - WidthOf(block.Below) / 2;
            foreach (var child in block.Below)
            {
                Place(child, left, bottom + Level, box);
                left += child.Width + Between;
            }
        }
        else
        {
            var id = $"{up!.Id}-{Panels.Count}";
            var columns = TopologyMap.Columns(block.Leaves.Count);
            var height = TopologyMap.TitleHeight + (block.Leaves.Count + columns - 1) / columns * (TopologyMap.LeafHeight + Gap);
            Panels.Add(new(id, up.Id, block.Title, x, y, block.Width, height));
            Lines.Add(new(id, "cable", TopologyMap.PathTo(up.X, up.Y, middle, y)));
            foreach (var (at, (device, text)) in block.Leaves.Index()) // a device can be in several networks
                Boxes.Add(new($"{id}-{device.Id}", id, $"/devices/{device.Id}", device.KindIcon, device.Name, (device.Status == DeviceStatus.Missing ? "missing, " : device.IsRunning == false ? "shut down, " : "") + text, false, device.Status == DeviceStatus.Missing,
                    x + Gap + at % columns * (TopologyMap.LeafWidth + Gap), y + TopologyMap.TitleHeight + at / columns * (TopologyMap.LeafHeight + Gap)));
            bottom = y + height;
        }
        Width = Math.Max(Width, x + block.Width + Margin);
        Height = Math.Max(Height, bottom + Margin);
    }
}
