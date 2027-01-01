using System.Net;
using System.Net.NetworkInformation;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Tests;

/// <summary>Networks drawn in code, and what has to come out of them.</summary>
public sealed class TopologyTests
{
    private static readonly Guid Source = Guid.NewGuid();
    private readonly List<Device> _devices = [];
    private readonly List<SourceRecord> _records = [];
    private readonly List<Link> _links = [];
    private int _macs;

    private Device Add(string name, DeviceKind kind, int ports = 0, Device? host = null)
    {
        var device = new Device { ParentId = host?.Id };
        (device.Entered.Name, device.Entered.Kind) = (name, kind);
        device.Interfaces.Add(new() { DeviceId = device.Id, Name = "eth0", Kind = InterfaceKind.Management, Mac = PhysicalAddress.Parse($"00005E0053{++_macs:X2}") });
        for (var i = 1; i <= ports; i++)
            device.Interfaces.Add(new() { DeviceId = device.Id, Name = $"p{i}" });
        _devices.Add(device);
        _records.Add(new() { SourceId = Source, Key = name, DeviceId = device.Id, Facts = new(name) { IsWhole = true } });
        return device;
    }

    private static PhysicalAddress Mac(Device device) => device.Interfaces[0].Mac!;
    private static Guid Port(Device device, int port) => device.Interfaces[port].Id;
    private SourceRecord RecordOf(Device device) => _records.Single(r => r.DeviceId == device.Id);

    /// <summary>The forwarding table of one port.</summary>
    private void Sees(Device device, int port, params Device[] others) => RecordOf(device).Facts.Interfaces.Add(new($"p{port}") { Behind = [.. others.Select(o => new SeenFact(Mac(o), 1))] });
    private void Neighbour(Device device, int port, Device other, string? theirPort) => RecordOf(device).Facts.Interfaces.Add(new($"p{port}") { Neighbours = [new(MacAddress.Format(Mac(other)), theirPort, null, other.Name)] });
    private void Uplink(Device device, Device uplink, bool wireless) => RecordOf(device).Facts = RecordOf(device).Facts with { UplinkKey = uplink.Name, IsWireless = wireless };
    private void Enter(Device device, Device uplink, int? port = null) => _links.Add(new() { DeviceId = device.Id, UplinkId = uplink.Id, UplinkInterfaceId = port is null ? null : Port(uplink, port.Value) });
    private Topology Read() => new(_devices, _records, _links);

    private void Is(Topology topology, Device device, Device uplink, int? port, LinkOrigin origin, bool isDirect = true)
    {
        var connection = topology.Of(device.Id).First();
        Assert.Equal((uplink.Name, port is null ? null : Port(uplink, port.Value), origin, isDirect), (_devices.Single(d => d.Id == connection.OtherEnd(device.Id).DeviceId).Name, connection.OtherEnd(device.Id).InterfaceId, connection.Origin, connection.IsDirect));
    }

    [Fact]
    public void One_address_on_a_port_is_what_is_plugged_in()
    {
        var (sw, nas, router) = (Add("sw", DeviceKind.Switch, 4), Add("nas", DeviceKind.Storage), Add("fw", DeviceKind.Router));
        Sees(sw, 1, nas);
        Sees(sw, 2, router);
        var topology = Read();
        Is(topology, nas, sw, 1, LinkOrigin.ForwardingTable);
        Assert.Equal(router.Id, topology.Root);
        Assert.Equal(nas.Id, Assert.Single(topology.On(sw.Id, Port(sw, 1))).Device.DeviceId);
    }

    [Fact]
    public void The_switch_adds_the_port_to_what_its_controller_knows()
    {
        var (sw, nas, ap, tv) = (Add("sw", DeviceKind.Switch, 4), Add("nas", DeviceKind.Storage), Add("ap", DeviceKind.AccessPoint, 1), Add("tv", DeviceKind.Other));
        Uplink(nas, sw, wireless: false);
        Uplink(ap, sw, wireless: false);
        Uplink(tv, ap, wireless: true);
        Sees(sw, 1, ap, tv);
        Sees(sw, 2, nas);
        var topology = Read();
        Is(topology, nas, sw, 2, LinkOrigin.ForwardingTable);
        Assert.Contains(topology.Of(ap.Id), c => c.EndOf(sw.Id).InterfaceId == Port(sw, 1));
        Is(topology, tv, ap, null, LinkOrigin.Controller);
    }

    /// <summary>What a computer with an agent says about its own cable.</summary>
    private void Claims(Device device, int port, Device other, string theirPort) => RecordOf(device).Facts.Interfaces.Add(new($"p{port}") { PluggedInto = [new(MacAddress.Format(Mac(other)), theirPort, null, other.Name)] });

    [Fact]
    public void A_computer_may_say_where_it_is_but_not_overrule_a_switch_or_lie_on_the_way()
    {
        var (a, b, pc, nas) = (Add("a", DeviceKind.Switch, 4), Add("b", DeviceKind.Switch, 4), Add("pc", DeviceKind.Computer, 2), Add("nas", DeviceKind.Storage, 1));
        Claims(pc, 1, a, "p1");
        Is(Read(), pc, a, 1, LinkOrigin.Host);

        // With a cable in each switch, it would be the only way between them.
        Claims(pc, 2, b, "p1");
        var topology = Read();
        Assert.Null(topology.Path(a.Id, b.Id));
        Assert.Single(topology.Path(pc.Id, b.Id)!);
        Assert.Single(topology.Path(a.Id, pc.Id)!);

        // A port of which a switch says something is taken.
        Neighbour(a, 2, b, "p2");
        Claims(nas, 1, a, "p2");
        topology = Read();
        Assert.Empty(topology.Of(nas.Id));
        Assert.Equal(b.Id, Assert.Single(topology.Path(a.Id, b.Id)!).OtherEnd(a.Id).DeviceId);
    }

    [Fact]
    public void Virtual_machines_are_where_their_host_is()
    {
        var (sw, host) = (Add("sw", DeviceKind.Switch, 4), Add("pve", DeviceKind.Server));
        var vm = Add("vm", DeviceKind.VirtualMachine, host: host);
        var other = Add("vm2", DeviceKind.VirtualMachine, host: host);
        Sees(sw, 1, vm, other); // the host itself may be known without an address
        var topology = Read();
        Is(topology, host, sw, 1, LinkOrigin.ForwardingTable);
        Assert.Empty(topology.Of(vm.Id));
        Assert.Single(topology.Path(vm.Id, sw.Id)!);
    }

    [Fact]
    public void What_is_on_the_internet_port_is_outside_on_every_switch()
    {
        var (sw, desk, pc, nas, stranger) = (Add("sw", DeviceKind.Switch, 4), Add("desk", DeviceKind.Switch, 5), Add("pc", DeviceKind.Computer), Add("nas", DeviceKind.Storage), Add("stranger", DeviceKind.Other));
        Sees(sw, 1, stranger, nas);
        Sees(sw, 2, nas);
        Sees(desk, 1, stranger);
        Sees(desk, 2, pc);
        sw.Interfaces[1].LeadsToInternet = true;
        var topology = Read();
        Assert.Empty(topology.Of(stranger.Id));
        Is(topology, pc, desk, 2, LinkOrigin.ForwardingTable);
        // Also seen inside, by the same switch.
        Assert.DoesNotContain(Mac(nas), Topology.Outside(_devices, _records));
        Is(topology, nas, sw, 2, LinkOrigin.ForwardingTable);
    }

    [Fact]
    public void Many_addresses_on_a_port_are_behind_something()
    {
        var (sw, desk, nas, pc) = (Add("sw", DeviceKind.Switch, 4), Add("desk", DeviceKind.Switch, 5), Add("nas", DeviceKind.Storage), Add("pc", DeviceKind.Computer));
        Sees(sw, 1, nas, pc);
        var topology = Read();
        Is(topology, nas, sw, 1, LinkOrigin.ForwardingTable, isDirect: false);

        // Known by its own address, or because a person entered where it is.
        _records.Clear();
        _records.AddRange(_devices.Select(d => new SourceRecord { SourceId = Source, Key = d.Name, DeviceId = d.Id, Facts = new(d.Name) { IsWhole = true } }));
        Sees(sw, 1, nas, pc, desk);
        topology = Read();
        Is(topology, desk, sw, 1, LinkOrigin.ForwardingTable);
        Is(topology, nas, desk, null, LinkOrigin.ForwardingTable, isDirect: false);

        RecordOf(sw).Facts.Interfaces.Clear();
        Sees(sw, 1, nas, pc);
        Enter(desk, sw, 1);
        topology = Read();
        Is(topology, desk, sw, 1, LinkOrigin.Entered);
        Is(topology, pc, desk, null, LinkOrigin.ForwardingTable, isDirect: false);
    }

    [Fact]
    public void An_address_that_nobody_knows_counts_too()
    {
        var (sw, nas) = (Add("sw", DeviceKind.Switch, 4), Add("nas", DeviceKind.Storage));
        RecordOf(sw).Facts.Interfaces.Add(new("p1") { Behind = [new(Mac(nas), 1), new(PhysicalAddress.Parse("00005E0053EE"), 1)] });
        Is(Read(), nas, sw, 1, LinkOrigin.ForwardingTable, isDirect: false);
    }

    [Fact]
    public void Two_switches_in_a_row_both_see_everything()
    {
        var (router, first, second) = (Add("fw", DeviceKind.Router), Add("sw1", DeviceKind.Switch, 4), Add("sw2", DeviceKind.Switch, 4));
        var (nas, pc) = (Add("nas", DeviceKind.Storage), Add("pc", DeviceKind.Computer));
        Sees(first, 1, router);
        Sees(first, 2, second, pc);
        Sees(first, 3, nas);
        Sees(second, 1, first, router, nas);
        Sees(second, 2, pc);
        var topology = Read();
        Is(topology, pc, second, 2, LinkOrigin.ForwardingTable);
        Is(topology, nas, first, 3, LinkOrigin.ForwardingTable);
        Is(topology, router, first, 1, LinkOrigin.ForwardingTable);
        var cable = Assert.Single(topology.Connections, c => c.OtherEnd(first.Id).DeviceId == second.Id || c.OtherEnd(second.Id).DeviceId == first.Id);
        Assert.Equal((Port(first, 2), Port(second, 1)), (cable.EndOf(first.Id).InterfaceId, cable.EndOf(second.Id).InterfaceId));
        Assert.Equal(4, topology.Connections.Count);
        Assert.Equal(3, topology.Path(pc.Id, router.Id)!.Count);
    }

    [Fact]
    public void What_a_controller_says_puts_wireless_devices_on_their_access_point()
    {
        var (sw, ap, tv) = (Add("sw", DeviceKind.Switch, 4), Add("ap", DeviceKind.AccessPoint, 1), Add("tv", DeviceKind.Other));
        Sees(sw, 1, ap, tv);
        Neighbour(sw, 1, ap, "p1");
        Uplink(tv, ap, wireless: true);
        var topology = Read();
        Is(topology, tv, ap, null, LinkOrigin.Controller);
        Is(topology, ap, sw, 1, LinkOrigin.Lldp);
        Assert.Equal(Port(ap, 1), topology.Of(ap.Id).First(c => c.Origin == LinkOrigin.Lldp).EndOf(ap.Id).InterfaceId);
        Assert.Equal(2, topology.Connections.Count);
    }

    [Fact]
    public void Entered_wins_and_a_contradiction_is_shown()
    {
        var (sw, desk, nas) = (Add("sw", DeviceKind.Switch, 4), Add("desk", DeviceKind.Switch, 5), Add("nas", DeviceKind.Storage));
        Enter(desk, sw, 1);
        Enter(nas, desk, 3);
        Sees(sw, 1, nas); // right: it is behind the switch that a person entered there
        var topology = Read();
        Is(topology, nas, desk, 3, LinkOrigin.Entered);
        Assert.Null(topology.Contradiction(nas.Id));

        RecordOf(sw).Facts.Interfaces.Clear();
        Sees(sw, 2, nas);
        topology = Read();
        Is(topology, nas, desk, 3, LinkOrigin.Entered);
        Assert.Equal(Port(sw, 2), topology.Contradiction(nas.Id)!.Uplink.InterfaceId);
    }

    [Fact]
    public void The_way_to_what_is_managed_is_protected()
    {
        var (router, sw, host, nas, pc) = (Add("fw", DeviceKind.Router, 1), Add("sw", DeviceKind.Switch, 6), Add("pve", DeviceKind.Server), Add("nas", DeviceKind.Storage), Add("pc", DeviceKind.Computer));
        var nexus = Add("nexus", DeviceKind.VirtualMachine, host: host);
        nexus.Interfaces[0].Addresses.Add(new() { Ip = IPAddress.Parse("192.0.2.9") });
        Network[] networks = [new() { Name = "Main", Prefix = IPNetwork.Parse("192.0.2.0/24"), VlanId = 10 }, new() { Name = "IoT", Prefix = IPNetwork.Parse("198.51.100.0/24"), VlanId = 20 }];
        Sees(sw, 1, router);
        Sees(sw, 2, host, nexus);
        Sees(sw, 3, nas);
        Sees(sw, 4, pc);

        ProtectedPaths Protect(params Protection[] entered) => new(Read(), _devices, networks, entered, [router.Id, sw.Id]);
        int[] Ports(ProtectedPaths paths) => [.. Enumerable.Range(1, 6).Where(p => paths.Ports.ContainsKey(Port(sw, p)))];

        var unknown = Protect();
        Assert.Contains("It is not known where Nexus runs.", unknown.Gaps);
        Assert.Equal([1], Ports(unknown)); // the uplink, always

        var paths = Protect(new Protection { DeviceId = nexus.Id, IsNexus = true }, new Protection { DeviceId = sw.Id, InterfaceId = Port(sw, 5) });
        Assert.Empty(paths.Gaps);
        Assert.Equal([1, 2, 5], Ports(paths));
        Assert.Equal([10], paths.Vlans.Keys);
        Assert.Contains("On the way from Nexus to fw", paths.Ports[Port(sw, 1)]);
        Assert.Equal([1, 2, 4], Ports(Protect(new Protection { DeviceId = nexus.Id, IsNexus = true }, new Protection { DeviceId = pc.Id })));

        // A way that isn't known is a gap, not a permission.
        RecordOf(sw).Facts.Interfaces.RemoveAll(f => f.Name == "p2");
        Assert.Contains("The way from Nexus to fw is not known.", Protect(new Protection { DeviceId = nexus.Id, IsNexus = true }).Gaps);
    }
}
