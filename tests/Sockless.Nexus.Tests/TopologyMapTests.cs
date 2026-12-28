using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Topology;
using Node = Sockless.Nexus.Features.Topology.ShowTopologyModel.Node;

namespace Sockless.Nexus.Tests;

/// <summary>What is drawn where on the topology map.</summary>
public sealed class TopologyMapTests
{
    private readonly List<Connection> _connections = [];

    private static Device Named(string name, DeviceKind kind)
    {
        var device = new Device();
        (device.Entered.Name, device.Entered.Kind) = (name, kind);
        return device;
    }

    private static Node Root(string name, DeviceKind kind) => new(Named(name, kind), "", [], 0);

    private Node Hang(Node parent, string name, DeviceKind kind, bool isWireless = false, bool isDirect = true)
    {
        var device = Named(name, kind);
        var via = Connect(device, parent.Device, isWireless, isDirect);
        var node = new Node(device, "on p1, seen", [], 0, via);
        parent.Children.Add(node);
        return node;
    }

    private Connection Connect(Device device, Device uplink, bool isWireless = false, bool isDirect = true)
    {
        var connection = new Connection(new(device.Id, Guid.NewGuid()), new(uplink.Id, Guid.NewGuid()), LinkOrigin.Lldp, isWireless, isDirect);
        _connections.Add(connection);
        return connection;
    }

    private static void NothingOverlaps(TopologyMap map)
    {
        (string Name, int X, int Y, int Width, int Height)[] outer =
        [
            .. map.Panels.Select(p => (p.Title, p.X, p.Y, p.Width, p.Height)),
            .. map.Boxes.Where(b => b.IsHub).Select(b => (b.Node.Device.Name, b.X, b.Y, b.Width, b.Height)),
        ];
        var leaves = map.Boxes.Where(b => !b.IsHub).Select(b => (b.Node.Device.Name, b.X, b.Y, b.Width, b.Height)).ToArray();
        foreach (var all in new[] { outer, leaves })
            foreach (var (at, a) in all.Index())
            {
                Assert.True(a.X >= 0 && a.Y >= 0 && a.X + a.Width <= map.Width && a.Y + a.Height <= map.Height, $"{a.Name} is outside");
                foreach (var b in all.Skip(at + 1))
                    Assert.False(a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height, $"{a.Name} is on {b.Name}");
            }
        foreach (var leaf in map.Boxes.Where(b => !b.IsHub))
        {
            var panel = map.Panels.Single(p => p.Id == leaf.Up);
            Assert.True(leaf.X >= panel.X && leaf.Y >= panel.Y && leaf.X + leaf.Width <= panel.X + panel.Width && leaf.Y + leaf.Height <= panel.Y + panel.Height, $"{leaf.Node.Device.Name} is outside its panel");
        }
    }

    [Fact]
    public void Everything_has_a_place_of_its_own_and_shares_a_panel_with_its_like()
    {
        var root = Root("fw", DeviceKind.Router);
        var sw = Hang(root, "sw", DeviceKind.Switch);
        var ap = Hang(sw, "ap", DeviceKind.AccessPoint);
        var server = Hang(sw, "pve", DeviceKind.Server);
        for (var i = 0; i < 17; i++) Hang(sw, $"pc-{i}", DeviceKind.Computer);
        for (var i = 0; i < 4; i++) Hang(sw, $"far-{i}", DeviceKind.Computer, isDirect: false);
        for (var i = 0; i < 7; i++) Hang(ap, $"tv-{i}", DeviceKind.Other, isWireless: true);
        server.Children.Add(new(Named("vm", DeviceKind.VirtualMachine), "runs here", [], 0));
        List<Node> trees = [root, Root("alone-1", DeviceKind.Switch), Root("alone-2", DeviceKind.Switch) with { Phones = 3 }];

        var map = new TopologyMap(trees, _connections, backbone: false);
        NothingOverlaps(map);
        Assert.Equal(35, map.Boxes.Count);
        Assert.Equal(["Made-up addresses: 3", "Plugged in: 17", "Runs here: 1", "Somewhere behind: 4", "Wireless: 7"], map.Panels.Select(p => p.Title).Order(StringComparer.Ordinal));
        Assert.Equal("wireless", map.Lines.Single(l => l.To == map.Panels.Single(p => p.Title == "Wireless: 7").Id).Style);
        Assert.Empty(map.SecondWays);

        // The backbone counts what it leaves out.
        var backbone = new TopologyMap(trees, _connections, backbone: true);
        NothingOverlaps(backbone);
        Assert.Equal(["alone-1", "alone-2", "ap", "fw", "pve", "sw"], backbone.Boxes.Select(b => b.Node.Device.Name).Order(StringComparer.Ordinal));
        Assert.Contains(backbone.Panels, p => p.Title == "Plugged in: 17");
        Assert.True(backbone.Width < map.Width);
    }

    [Fact]
    public void A_bundle_is_one_line_and_a_ring_shows_its_second_way()
    {
        var root = Root("sw1", DeviceKind.Switch);
        var (second, third) = (Hang(root, "sw2", DeviceKind.Switch), Hang(root, "sw3", DeviceKind.Switch));
        Connect(second.Device, root.Device);
        var ring = Connect(third.Device, second.Device);
        var map = new TopologyMap([root], _connections, backbone: false);
        Assert.Equal("on p1, seen, 2 cables", map.TextOf(second));
        Assert.Equal("on p1, seen", map.TextOf(third));
        Assert.Same(ring, Assert.Single(map.SecondWays).Connection);
        Assert.Equal(2, map.Lines.Count);
    }

    [Fact]
    public void What_is_missing_says_so()
    {
        var root = Root("sw", DeviceKind.Switch);
        var nas = Hang(root, "nas", DeviceKind.Storage);
        nas.Device.Status = DeviceStatus.Missing;
        var map = new TopologyMap([root], _connections, backbone: false);
        Assert.Equal("missing, on p1, seen", map.TextOf(nas));
        Assert.True(map.Boxes.Single(b => b.Node == nas).IsMissing);
    }
}
