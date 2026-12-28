using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Snmp;

namespace Sockless.Nexus.Tests;

/// <summary>A switch of no brand in particular that net-snmp plays, see dev/fake-unifi-switch/Dockerfile.other.</summary>
public sealed class SnmpSwitchTests : IAsyncLifetime
{
    private IContainer _switch = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        const string name = "sockless-nexus-fake-snmp-switch:tests";
        await new ImageFromDockerfileBuilder().WithDockerfileDirectory(CommonDirectoryPath.GetSolutionDirectory(), "dev/fake-unifi-switch").WithDockerfile("Dockerfile.other").WithName(name).WithDeleteIfExists(false).WithCleanUp(false).Build().CreateAsync(Ct);
        _switch = new ContainerBuilder(name).WithPortBinding("161/udp", true).WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("NET-SNMP version")).Build();
        await _switch.StartAsync(Ct);
    }

    public ValueTask DisposeAsync() => _switch.DisposeAsync();

    private Task<Snapshot> CollectAsync(Dictionary<string, string>? fields = null) =>
        new SnmpCollector().CollectAsync(new($"snmp://127.0.0.1:{_switch.GetMappedPublicPort("161/udp")}/", fields ?? new() { ["user"] = "nexus", ["password"] = "made-up-password", ["encryption"] = "made-up-password" }, null), Ct);

    [Fact]
    public async Task Reads_the_switch_and_what_is_behind_its_ports()
    {
        var snapshot = await CollectAsync();
        Assert.Empty(snapshot.Problems);
        var device = snapshot.Devices[0];
        Assert.Equal(("bridge/00:00:5e:00:53:40", "sw-shed", "Example", "EX-8", "EXAMPLE0001", "1.2.3"), (device.Key, device.Name, device.Manufacturer, device.Model, device.SerialNumber, device.Software));
        Assert.Equal(["1 default", "20 IoT"], device.Vlans.Select(v => $"{v.Id} {v.Name}"));
        Assert.Equal(["gi1 True True 1000 1: 20", "gi2 True False  20: ", "gi3 False False  1: ", "Vlan1 True True  : "],
            device.Interfaces.Select(p => $"{p.Name} {p.IsEnabled} {p.IsUp} {p.SpeedMbps} {p.UntaggedVlan}: {string.Join(' ', p.TaggedVlans)}"));
        Assert.Equal("to the house", device.Interfaces[0].Description);
        Assert.Equal("192.0.2.9", Assert.Single(device.Interfaces[3].Addresses).Ip.ToString());
        Assert.Equal("ap-hall", Assert.Single(device.Interfaces[0].Neighbours).Name); // LLDP has other numbers than the forwarding table
        Assert.Equal(["00:00:5e:00:53:12 1", "00:00:5e:00:53:21 20"], device.Interfaces.SelectMany(p => p.Behind).Select(b => $"{MacAddress.Format(b.Mac)} {b.VlanId}"));
        Assert.Equal(["mac/00:00:5e:00:53:12", "mac/00:00:5e:00:53:21"], snapshot.Devices.Skip(1).Select(d => d.Key));
        Assert.All(snapshot.Devices.Skip(1), d => Assert.False(d.IsWhole));
    }

    [Fact]
    public async Task Another_password_for_encryption_and_SHA_256_work()
    {
        var fields = new Dictionary<string, string> { ["user"] = "nexus256", ["password"] = "made-up-password", ["encryption"] = "another-made-up-one", ["sha256"] = "true" };
        Assert.Equal(3, (await CollectAsync(fields)).Devices.Count);
        fields.Remove("sha256");
        Assert.Contains("password", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync(fields))).Message);
    }

    [Fact]
    public async Task What_it_leaves_out_never_looks_complete()
    {
        var rows = await File.ReadAllLinesAsync(Path.Combine(CommonDirectoryPath.GetSolutionDirectory().DirectoryPath, "dev/fake-unifi-switch/other.txt"), Ct);
        Task WithoutAsync(string below) => _switch.CopyAsync(Encoding.UTF8.GetBytes(string.Join('\n', rows.Where(r => !r.StartsWith(below, StringComparison.Ordinal))) + "\n"), "/srv/answers.txt", ct: Ct);

        await WithoutAsync(".1.3.6.1.2.1.17.7.1.2.");
        var snapshot = await CollectAsync();
        Assert.Contains("forwarding table is empty", Assert.Single(snapshot.Problems));
        Assert.Single(snapshot.Devices);

        await WithoutAsync(".1.3.6.1.2.1.2.");
        Assert.Contains("no ports", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync())).Message);
        await WithoutAsync(".1.3.6.1.2.1.17.1.1.");
        Assert.Contains("which switch it is", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync())).Message);
    }

    [Theory]
    [InlineData("sw.example.com", "snmp://sw.example.com:161/")]
    [InlineData("snmp://192.0.2.9:1161", "snmp://192.0.2.9:1161/")]
    [InlineData("http://192.0.2.9", null)]
    public void Addresses(string text, string? expected) => Assert.Equal(expected, new SnmpCollector().ParseAddress(text));
}
