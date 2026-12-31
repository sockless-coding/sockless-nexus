using Sockless.Nexus.Domain;
using Node = Sockless.Nexus.Features.Topology.ShowTopologyModel.Node;

namespace Sockless.Nexus.Features.Topology;

/// <summary>
/// Where everything goes on the topology map. What others hang from gets a box of its own; the rest shares a panel per kind of
/// connection, or a switch with many devices would be as wide as all of them. Whole numbers, so that the culture can't break the SVG.
/// </summary>
public sealed class TopologyMap
{
    public const int HubWidth = 200, HubHeight = 48, LeafWidth = 184, LeafHeight = 40, TitleHeight = 26;
    private const int Gap = 8, Between = 24, Level = 72, Margin = 24, RowWidth = 1200;

    /// <param name="Up">The id of the panel or box above it.</param>
    public sealed record Box(Node Node, string? Up, bool IsHub, int X, int Y)
    {
        public string Id => Node.Device.Id.ToString();
        public bool IsMissing => Node.Device.Status == DeviceStatus.Missing;
        public int Width => IsHub ? HubWidth : LeafWidth;
        public int Height => IsHub ? HubHeight : LeafHeight;
    }

    public sealed record Panel(string Id, string Up, string Title, int X, int Y, int Width, int Height);

    /// <param name="To">The id of what it leads down to. Null for a second way.</param>
    public sealed record Line(string? To, string Style, string Path, string? Text = null, int X = 0, int Y = 0);

    private sealed record Block(int Width, Node? Hub, string Title, string Style, List<Node> Leaves, List<Block> Below);

    private readonly Dictionary<Guid, int> _cables = [];
    private readonly bool _backbone;

    public List<Box> Boxes { get; } = [];
    public List<Panel> Panels { get; } = [];
    public List<Line> Lines { get; } = [];
    public List<(Connection Connection, Line Line)> SecondWays { get; } = [];

    /// <summary>Where the box of the internet goes, above the first root. Null when nobody knows which router leads there.</summary>
    public (int X, int Y)? Internet { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>Where the first root is, to start there.</summary>
    public int Middle => Boxes is [var first, ..] ? first.X + first.Width / 2 : 0;

    public TopologyMap(IReadOnlyList<Node> trees, IReadOnlyList<Connection> connections, bool backbone, IReadOnlyList<Routing.WayOut>? internet = null)
    {
        _backbone = backbone;
        var nodes = trees.SelectMany(Flatten).ToDictionary(n => n.Device.Id);
        List<Connection> others = [];
        foreach (var connection in connections)
        {
            var (a, b) = (connection.Device.DeviceId, connection.Uplink.DeviceId);
            if (!nodes.TryGetValue(a, out var one) || !nodes.TryGetValue(b, out var other) || one.Via == connection || other.Via == connection)
                continue;
            // More cables between the same two, such as a bundle, are one line.
            if ((one.Via?.OtherEnd(a).DeviceId == b ? one : other.Via?.OtherEnd(b).DeviceId == a ? other : null) is not { } child)
                others.Add(connection);
            else if (connection is { IsDirect: true, IsWireless: false } && child.Via is { IsDirect: true, IsWireless: false })
                _cables[child.Device.Id] = _cables.GetValueOrDefault(child.Device.Id, 1) + 1;
        }

        // Networks that aren't connected are next to each other, as far as they fit.
        var above = internet is [_, ..] ? HubHeight + Level : 0;
        var (x, y) = (Margin, Margin + above);
        foreach (var tree in trees)
        {
            var block = Measure(tree);
            if (x > Margin && x + block.Width > RowWidth)
                (x, y) = (Margin, Height + Between);
            Place(block, x, y, null);
            x += block.Width + Between * 2;
        }

        var boxes = Boxes.ToDictionary(b => b.Node.Device.Id);
        foreach (var way in internet ?? [])
            if (boxes.TryGetValue(way.Router.Id, out var router))
            {
                var (from, to) = (Boxes[0].X + HubWidth / 2, router.X + router.Width / 2);
                Internet = (Boxes[0].X, Margin);
                if (router == Boxes[0])
                {
                    Boxes[0] = router with { Up = "internet" };
                    Lines.Add(new(router.Id, "cable", PathTo(Boxes[0].X, Margin, to, router.Y), way.Text, to + 8, router.Y - 12));
                }
                else // another router with a way out, somewhere further down
                    Lines.Add(new(null, "cable", $"M{from} {Margin + HubHeight}C{from} {router.Y} {to} {Margin + HubHeight} {to} {router.Y}"));
            }
        foreach (var connection in others)
            if (boxes.TryGetValue(connection.Device.DeviceId, out var from) && boxes.TryGetValue(connection.Uplink.DeviceId, out var to))
            {
                var (x1, y1, x2, y2) = (from.X + from.Width / 2, from.Y + from.Height / 2, to.X + to.Width / 2, to.Y + to.Height / 2);
                var top = Math.Max(0, Math.Min(y1, y2) - Level);
                SecondWays.Add((connection, new(null, StyleOf(connection), $"M{x1} {y1}C{x1} {top} {x2} {top} {x2} {y2}")));
            }
    }

    /// <summary>How a device is connected, in words.</summary>
    public string TextOf(Node node) => (node.Device.Status == DeviceStatus.Missing ? "missing, " : node.Device.IsRunning == false ? "shut down, " : "") + node.How + (_cables.TryGetValue(node.Device.Id, out var cables) ? $", {cables} cables" : "");

    /// <summary>SVG doesn't cut off text by itself.</summary>
    public static string Short(string text, int length) => text.Length <= length ? text : text[..(length - 1)].TrimEnd() + "…";

    private static IEnumerable<Node> Flatten(Node node) => node.Children.SelectMany(Flatten).Prepend(node);
    private static bool IsHub(Node node) => node.IsHost || node.Children.Count > 0 || node.Phones > 0 || node.Device.Kind is DeviceKind.Router or DeviceKind.Switch or DeviceKind.AccessPoint;
    private static string StyleOf(Connection? connection) => connection switch { null => "guest", { IsWireless: true } => "wireless", { IsDirect: false } => "behind", _ => "cable" };

    private static string TitleOf(string style) => style switch { "guest" => "Runs here", "wireless" => "Wireless", "behind" => "Somewhere behind", _ => "Plugged in" };

    internal static int Columns(int leaves) => Math.Max(1, (int)Math.Ceiling(Math.Sqrt(leaves / 3.0)));

    private Block Measure(Node node)
    {
        List<Block> below = [];
        foreach (var group in node.Children.Where(c => !IsHub(c)).GroupBy(c => StyleOf(c.Via)))
        {
            List<Node> leaves = _backbone ? [] : [.. group];
            below.Add(new(Columns(leaves.Count) * (LeafWidth + Gap) + Gap, null, $"{TitleOf(group.Key)}: {group.Count()}", group.Key, leaves, []));
        }
        if (node.Phones > 0)
            below.Add(new(LeafWidth + Gap * 2, null, $"Made-up addresses: {node.Phones}", "cable", [], []));
        below.AddRange(node.Children.Where(IsHub).Select(Measure));
        return new(Math.Max(HubWidth, WidthOf(below)), node, "", StyleOf(node.Via), [], below);
    }

    private static int WidthOf(List<Block> blocks) => blocks.Sum(b => b.Width) + Math.Max(0, blocks.Count - 1) * Between;

    private void Place(Block block, int x, int y, Box? up)
    {
        var middle = x + block.Width / 2;
        var bottom = y + HubHeight;
        if (block.Hub is { } hub)
        {
            var box = new Box(hub, up?.Id, true, middle - HubWidth / 2, y);
            Boxes.Add(box);
            if (up is not null)
                Lines.Add(new(box.Id, block.Style, PathTo(up.X, up.Y, middle, y), TextOf(hub), middle + 8, y - 12));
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
            var columns = Columns(block.Leaves.Count);
            var rows = (block.Leaves.Count + columns - 1) / columns;
            var height = TitleHeight + rows * (LeafHeight + Gap);
            Panels.Add(new(id, up.Id, block.Title, x, y, block.Width, height));
            Lines.Add(new(id, block.Style, PathTo(up.X, up.Y, middle, y)));
            foreach (var (at, leaf) in block.Leaves.Index())
                Boxes.Add(new(leaf, id, false, x + Gap + at % columns * (LeafWidth + Gap), y + TitleHeight + at / columns * (LeafHeight + Gap)));
            bottom = y + height;
        }
        Width = Math.Max(Width, x + block.Width + Margin);
        Height = Math.Max(Height, bottom + Margin);
    }

    /// <summary>From the box above, by its corner, down to a place.</summary>
    internal static string PathTo(int upX, int upY, int x, int y) => $"M{upX + HubWidth / 2} {upY + HubHeight}V{upY + HubHeight + 24}H{x}V{y}";
}
