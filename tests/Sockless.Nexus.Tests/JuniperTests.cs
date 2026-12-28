using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Juniper;

namespace Sockless.Nexus.Tests;

public sealed class JuniperTests(JunosFixture fixture)
{
    private static readonly JuniperCollector Collector = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Ports_vlans_neighbours_and_the_forwarding_table_are_read()
    {
        await using var junos = await fixture.StartAsync();
        var snapshot = await Collector.CollectAsync(await junos.ConnectionAsync(), Ct);

        Assert.Empty(snapshot.Problems);
        var device = Assert.Single(snapshot.Devices, d => d.IsWhole);
        // What is behind its ports, each once, and without the switch itself.
        Assert.Equal(["mac/00:00:5e:00:53:01", "mac/00:00:5e:00:53:02", "mac/00:00:5e:00:53:03", "mac/00:00:5e:00:53:12", "mac/00:00:5e:00:53:21", "mac/00:00:5e:00:53:f1"], snapshot.Devices.Where(d => !d.IsWhole).Select(d => d.Key).Order());
        // The unit has another number than its VLAN.
        Assert.Equal(["192.0.2.0/24 10 main "], snapshot.Networks.Select(n => $"{n.Prefix} {n.VlanId} {n.Name} {n.Gateway}"));
        Assert.Equal(("chassis/EX0000000001", "sw-core", DeviceKind.Switch, "EX-EXAMPLE-8T", "EX0000000001", "Junos 12.3R1.7"), (device.Key, device.Name, device.Kind, device.Model, device.SerialNumber, device.Software));
        Assert.Equal(["10 main", "20 iot", "30 guests"], device.Vlans.Select(v => $"{v.Id} {v.Name}"));
        Assert.Equal(["ge-0/0/0", "ge-0/0/1", "ge-0/0/2", "ge-0/0/10", "xe-0/1/0", "me0", "vlan.1"], device.Interfaces.Select(i => i.Name));
        Assert.Equal("192.0.2.2", device.Interfaces[^1].Addresses.Single().Ip.ToString());

        var (first, second, off, busy, uplink) = (device.Interfaces[0], device.Interfaces[1], device.Interfaces[2], device.Interfaces[3], device.Interfaces[4]);
        Assert.Equal(("to ap-hall", true, true, 1000, Poe.Delivering, 10), (first.Description, first.IsEnabled, first.IsUp, first.SpeedMbps, first.Poe, first.UntaggedVlan));
        Assert.Equal([20], first.TaggedVlans);
        Assert.Equal(new NeighbourFact("00:00:5e:00:53:12", null, "eth0", "ap-hall"), Assert.Single(first.Neighbours));
        Assert.Equal((null, Poe.Off, 10), (second.SpeedMbps, second.Poe, second.UntaggedVlan));
        Assert.Equal((false, false, (Poe?)null, (int?)null), (off.IsEnabled, off.IsUp, off.Poe, off.UntaggedVlan));
        Assert.Equal([new(MacAddress.Parse("00:00:5e:00:53:02")!, 10), new(MacAddress.Parse("00:00:5e:00:53:03")!, 10)], busy.Behind);
        Assert.Equal((10000, (int?)null), (uplink.SpeedMbps, uplink.UntaggedVlan));
        Assert.Equal([10, 20], uplink.TaggedVlans);
    }

    [Fact]
    public async Task What_can_not_be_read_makes_it_partial_and_old_encryption_needs_permission()
    {
        await using var junos = await fixture.StartAsync();
        var connection = await junos.ConnectionAsync();

        var fields = new Dictionary<string, string>(connection.Fields);
        fields.Remove(JunosSession.OldAlgorithms);
        Assert.Contains("too old", (await Assert.ThrowsAsync<SourceException>(() => Collector.CollectAsync(connection with { Fields = fields }, Ct))).Message);

        await junos.RunAsync("rm /fake/replies/get-poe-interface-information.xml"); // a model without it
        Assert.Empty((await Collector.CollectAsync(connection, Ct)).Problems);
        await junos.RunAsync("rm /fake/replies/get-lldp-neighbors-information.xml");
        var partial = await Collector.CollectAsync(connection, Ct);
        Assert.StartsWith("LLDP neighbours: It answered:", Assert.Single(partial.Problems));
        Assert.Equal(7, partial.Devices.Single(d => d.IsWhole).Interfaces.Count);
        await junos.RunAsync("rm /fake/replies/get-vlan-information-extensive.xml");
        Assert.Equal(["192.0.2.0/24  vlan.1"], (await Collector.CollectAsync(connection, Ct)).Networks.Select(n => $"{n.Prefix} {n.VlanId} {n.Name}"));

        await junos.WriteAsync("/fake/replies/get-vlan-information.xml", "<l2ng-l2ald-vlan-instance-information><l2ng-l2ald-vlan-instance-group><l2ng-l2rtb-vlan-name>x</l2ng-l2rtb-vlan-name></l2ng-l2ald-vlan-instance-group></l2ng-l2ald-vlan-instance-information>");
        Assert.Contains((await Collector.CollectAsync(connection, Ct)).Problems, p => p.Contains("newer kind of VLAN"));

        await junos.RunAsync("rm /fake/replies/get-chassis-inventory.xml");
        await Assert.ThrowsAnyAsync<SourceException>(() => Collector.CollectAsync(connection, Ct));
    }
}
