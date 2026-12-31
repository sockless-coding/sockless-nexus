using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Topology;
using Sockless.Nexus.Integrations.PfSense;
using NetworkInterface = Sockless.Nexus.Domain.NetworkInterface;

namespace Sockless.Nexus.Tests;

/// <summary>Which router leads to the internet and what is in each network, without a database.</summary>
public sealed class RoutingTests
{
    private readonly List<Device> _devices = [];
    private readonly List<SourceRecord> _records = [];
    private readonly List<Network> _networks = [];
    private readonly List<Link> _links = [];

    private Device Add(string name, DeviceKind kind, params string[] ips)
    {
        var device = new Device();
        (device.Entered.Name, device.Entered.Kind) = (name, kind);
        foreach (var (at, ip) in ips.Index())
            device.Interfaces.Add(new() { DeviceId = device.Id, Name = $"eth{at}", Addresses = { new() { Ip = IPAddress.Parse(ip) } } });
        _devices.Add(device);
        return device;
    }

    /// <summary>What a firewall says about itself.</summary>
    private void Upstream(Device device, string name, string ip) => _records.Add(new()
    {
        DeviceId = device.Id, Key = $"{_records.Count}", Facts = new("firewall") { IsWhole = true, Kind = DeviceKind.Router, Interfaces = [new(name) { IsUpstream = true, Addresses = [new(IPAddress.Parse(ip))] }] },
    });

    private Network Net(string name, string? prefix, int? vlan = null, string? gateway = null, Guid? source = null)
    {
        var network = new Network { Name = name, Prefix = Network.ParsePrefix(prefix), VlanId = vlan, Gateway = gateway is null ? null : IPAddress.Parse(gateway), SourceId = source };
        _networks.Add(network);
        return network;
    }

    private Routing Read(params Guid[] earlier) => new(_devices, _records, _networks, new(_devices, _records, _links), earlier.ToHashSet());

    private static string Of(Routing.Segment segment) => $"{segment.First.Name} by {segment.Router?.Name}: {string.Join(" ", segment.Members.Select(m => m.Device.Name).Order(StringComparer.Ordinal))}";

    [Fact]
    public void A_virtual_firewall_is_the_way_to_the_internet()
    {
        var firewall = Add("fw", DeviceKind.VirtualMachine, "198.51.100.2", "192.0.2.1", "192.0.2.129");
        Upstream(firewall, "WAN (em0)", "198.51.100.2");
        Add("nas", DeviceKind.Storage, "192.0.2.10", "192.0.2.140");
        Add("modem", DeviceKind.Other, "198.51.100.1");
        Add("lost", DeviceKind.Computer);
        Net("WAN", "198.51.100.0/24");
        Net("LAN", "192.0.2.0/25", gateway: "192.0.2.1");
        Net("IoT", "192.0.2.128/25", 20, "192.0.2.129");
        var routing = Read();
        Assert.Equal(("fw", "through WAN (em0)"), (Assert.Single(routing.Internet).Router.Name, routing.Internet[0].Text));
        Assert.Equal(["LAN by fw: nas", "IoT by fw: nas", "WAN by fw: modem"], routing.Segments.Select(Of));
        Assert.Equal([false, false, true], routing.Segments.Select(s => s.IsUpstream));
        Assert.Equal("VLAN 20, 192.0.2.128/25", routing.Segments[1].Range);
        Assert.Equal("eth2", routing.Segments[1].Port);
        Assert.Equal(1, routing.Elsewhere);
    }

    [Fact]
    public void A_router_behind_another_one_does_not_lead_to_the_internet_itself()
    {
        var (outer, inner) = (Add("outer", DeviceKind.Router, "203.0.113.2", "192.0.2.1"), Add("inner", DeviceKind.Router, "192.0.2.2", "198.51.100.1"));
        Upstream(outer, "WAN", "203.0.113.2");
        Upstream(inner, "WAN", "192.0.2.2");
        Net("Home", "192.0.2.0/24", gateway: "192.0.2.1");
        Net("Lab", "198.51.100.0/24", gateway: "198.51.100.1");
        var routing = Read();
        Assert.Equal("outer", Assert.Single(routing.Internet).Router.Name);
        var map = new NetworkMap(routing);
        string? Above(string name) => map.Boxes.Single(b => b.Name == name).Up is { } up ? map.Boxes.Single(b => b.Id == up).Name : null;
        Assert.Equal([null, "Internet", "outer", "Home", "inner"], ((string[])["Internet", "outer", "Home", "inner", "Lab"]).Select(Above));
    }

    [Fact]
    public void Without_a_word_about_the_internet_only_a_single_router_counts()
    {
        Add("one", DeviceKind.Router, "192.0.2.1");
        Assert.Equal("the only router", Assert.Single(Read().Internet).Text);
        Add("two", DeviceKind.Router, "192.0.2.2");
        Assert.Empty(Read().Internet);
        Net("LAN", "192.0.2.0/24");
        Assert.Null(Assert.Single(Read().Segments).Router); // two could be it, and nobody says which
    }

    [Fact]
    public void Ranges_of_one_network_belong_together()
    {
        var source = Guid.NewGuid();
        Net("LAN", "2001:db8::/64", source: source);
        Net("LAN", "192.0.2.0/25", source: source);
        Net("vlan20", null, 20);
        Net("IoT", "192.0.2.128/25", 20);
        Assert.Equal(["LAN 192.0.2.0/25, 2001:db8::/64", "IoT VLAN 20, 192.0.2.128/25"], Read().Segments.Select(s => $"{s.First.Name} {s.Range}"));
        Net("Other site", "198.51.100.0/24", 20); // the same number for something else
        Assert.Equal(["LAN", "IoT", "Other site"], Read().Segments.Select(s => s.First.Name));
    }

    [Fact]
    public void A_port_or_a_later_address_says_which_network_it_is()
    {
        var (sw, camera, old) = (Add("sw", DeviceKind.Switch), Add("camera", DeviceKind.Camera), Add("old", DeviceKind.Computer, "192.0.2.9"));
        var port = new NetworkInterface { DeviceId = sw.Id, Name = "Port 7", UntaggedVlan = 30 };
        sw.Interfaces.Add(port);
        _links.Add(new() { DeviceId = camera.Id, UplinkId = sw.Id, UplinkInterfaceId = port.Id });
        Net("Cameras", null, 30);
        Net("LAN", "192.0.2.0/24");
        Assert.Equal(["LAN by : old", "Cameras by : camera"], Read().Segments.Select(Of));
        Assert.Equal("by its port, Port 7", Read().Segments[1].Members[0].Text);
        Assert.Empty(Read(old.Interfaces[0].Addresses[0].Id).Segments[0].Members);
    }

    [Fact]
    public void Nothing_overlaps_on_the_map_of_networks()
    {
        var firewall = Add("fw", DeviceKind.Router, [.. Enumerable.Range(0, 6).Select(n => $"10.0.{n}.1")]);
        Upstream(firewall, "WAN", "203.0.113.2");
        for (var n = 0; n < 6; n++)
        {
            Net($"Net {n}", $"10.0.{n}.0/24", n + 10, $"10.0.{n}.1");
            for (var i = 0; i < n * 5; i++)
                Add($"pc-{n}-{i}", DeviceKind.Computer, $"10.0.{n}.{i + 10}");
        }
        Net("Nobody's", "192.0.2.0/24");
        var map = new NetworkMap(Read());
        Assert.Equal(1 + 1 + 7 + 75, map.Boxes.Count);
        Assert.Equal(map.Boxes.Count, map.Boxes.Select(b => b.Id).Distinct().Count());
        var hubs = map.Boxes.Where(b => b.IsHub).Select(b => (b.X, b.Y, b.Width, b.Height)).Concat(map.Panels.Select(p => (p.X, p.Y, p.Width, p.Height))).ToArray();
        foreach (var all in new[] { hubs, [.. map.Boxes.Where(b => !b.IsHub).Select(b => (b.X, b.Y, b.Width, b.Height))] })
            foreach (var (at, a) in all.Index())
            {
                Assert.True(a.X >= 0 && a.Y >= 0 && a.X + a.Width <= map.Width && a.Y + a.Height <= map.Height);
                Assert.DoesNotContain(all.Skip(at + 1), b => a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height);
            }
    }

    [Fact]
    public void A_tunnel_is_not_the_internet()
    {
        var answer = JsonDocument.Parse("""{"hostname":"fw","interfaces":[{"name":"WAN","device":"em0","ip":"203.0.113.2","bits":24,"upstream":true},{"name":"VPN","device":"ovpnc1","ip":"198.51.100.9","bits":24,"upstream":true},{"name":"WG","device":"tun_wg0","ip":"198.51.100.129","bits":25,"upstream":true},{"name":"OPT","device":"em2","upstream":true},{"name":"LAN","device":"em1","ip":"192.0.2.1","bits":24,"upstream":false}]}""").RootElement;
        Assert.Equal(["WAN (em0)"], FirewallFacts.Read(answer, DateTimeOffset.UtcNow).Devices[0].Interfaces.Where(i => i.IsUpstream).Select(i => i.Name));
    }
}

/// <summary>The same on the page.</summary>
public sealed class TopologyPageTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task ReadAsync(SourceKind kind, Action<Snapshot> fill)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        var source = new Source { Name = $"{kind}", Kind = kind, Address = "https://192.0.2.1/", Enabled = true, NextRunAt = DateTimeOffset.UtcNow.AddDays(1) };
        db.Sources.Add(source);
        await db.SaveChangesAsync(Ct);
        var snapshot = new Snapshot();
        fill(snapshot);
        await scope.ServiceProvider.GetRequiredService<Reconciler>().ApplyAsync(source, snapshot, DateTimeOffset.UtcNow, Ct);
        await db.SaveChangesAsync(Ct);
    }

    private static InterfaceFact Card(string name, int mac, string? ip = null, bool isUpstream = false) => new(name)
    {
        Mac = MacAddress.Parse($"00:00:5e:00:53:{mac:x2}"), MacIsAssigned = true, IsUpstream = isUpstream, Addresses = ip is null ? [] : [new(IPAddress.Parse(ip), Assignment.Static, DateTimeOffset.UtcNow)],
    };

    private async Task FillAsync(bool isPlaced)
    {
        await _app.ReadyAsync();
        await ReadAsync(SourceKind.Proxmox, s => s.Devices.AddRange([
            new("node/pve") { IsWhole = true, Name = "pve", Kind = DeviceKind.Server, Interfaces = [Card("nic0", 1, "192.0.2.5")] },
            new("qemu/100") { IsWhole = true, Name = "fw-vm", Kind = DeviceKind.VirtualMachine, ParentKey = "node/pve", IsRunning = true, Interfaces = [Card("net0", 2), Card("net1", 3)] },
            new("qemu/101") { IsWhole = true, Name = "web", Kind = DeviceKind.VirtualMachine, ParentKey = "node/pve", IsRunning = true, Interfaces = [Card("net0", 4, "192.0.2.140")] }]));
        await ReadAsync(SourceKind.PfSense, s =>
        {
            s.Devices.Add(new("firewall") { IsWhole = true, Name = "fw", Kind = DeviceKind.Router, Interfaces = [Card("WAN (vtnet0)", 2, "198.51.100.2", isUpstream: true), Card("LAN (vtnet1)", 3, "192.0.2.1"), Card("IoT (vtnet1.20)", 3, "192.0.2.129")] });
            s.Networks.AddRange([new(Network.ParsePrefix("192.0.2.0/25")!.Value, "LAN") { Gateway = IPAddress.Parse("192.0.2.1") }, new(Network.ParsePrefix("192.0.2.128/25")!.Value, "IoT") { VlanId = 20, Gateway = IPAddress.Parse("192.0.2.129") }]);
        });
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        var (sw, pc) = (new Device(), new Device());
        (sw.Entered.Name, sw.Entered.Kind, pc.Entered.Name, pc.Entered.Kind) = ("sw-core", DeviceKind.Switch, "desk", DeviceKind.Computer);
        var port = new NetworkInterface { DeviceId = sw.Id, Name = "Port 1", UntaggedVlan = 1, TaggedVlans = [20] };
        sw.Interfaces.Add(port);
        db.Devices.AddRange(sw, pc);
        db.Links.Add(new() { DeviceId = pc.Id, UplinkId = sw.Id });
        if (isPlaced)
            db.Links.Add(new() { DeviceId = await db.Devices.Where(d => d.Discovered.Name == "pve").Select(d => d.Id).SingleAsync(Ct), UplinkId = sw.Id, UplinkInterfaceId = port.Id });
        await db.SaveChangesAsync(Ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_virtual_firewall_is_on_top_whether_or_not_its_host_has_a_place(bool isPlaced)
    {
        await FillAsync(isPlaced);
        var viewer = await _app.SignedInAsync(Role.Viewer);
        string Up(string html, string name) => Regex.Match(html, $"data-up=\"([^\"]*)\" aria-label=\"{name},").Groups[1].Value;
        string Id(string html, string name) => Regex.Match(html, $"data-node=\"([^\"]*)\"[^>]* aria-label=\"{name},").Groups[1].Value;

        var map = await viewer.GetStringAsync("/topology", Ct);
        Assert.Contains("data-node=\"internet\"", map);
        Assert.Contains("through WAN (vtnet0)", map);
        var firewall = Regex.Match(map, "aria-label=\"(fw(-vm)?),").Groups[1].Value;
        Assert.Equal("internet", Up(map, firewall));
        Assert.Equal(Id(map, firewall), Up(map, "pve"));
        Assert.Single(Regex.Matches(map, $"aria-label=\"{firewall},"));
        Assert.Equal(isPlaced ? Id(map, "pve") : "", Up(map, "sw-core"));

        var networks = await viewer.GetStringAsync("/topology?view=networks", Ct);
        foreach (var expected in (string[])["Networks and VLANs</h2>", "VLAN 20, 192.0.2.128/25", "aria-label=\"web, 192.0.2.140\"", "aria-label=\"pve, 192.0.2.5\"", "Router in a virtual machine"])
            Assert.Contains(expected, networks);
        Assert.DoesNotContain("sw-core", networks); // one view at a time, and it has no address

        Assert.Contains($"{firewall}</a> <span class=\"secondary small\">through WAN", await viewer.GetStringAsync("/topology?view=tree", Ct));
        var table = await viewer.GetStringAsync("/topology?view=table", Ct);
        Assert.Contains("<td>Internet</td>", table);
        Assert.Equal(isPlaced, table.Contains("<td class=\"mono\">1, tagged 20</td>"));
        if (!isPlaced)
            Assert.Contains($"On it: {firewall}, web", await viewer.GetStringAsync("/topology?view=unplaced", Ct));
    }
}
