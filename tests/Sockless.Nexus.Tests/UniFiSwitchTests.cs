using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Integrations.UniFi;

namespace Sockless.Nexus.Tests;

/// <summary>A controller made of plain objects, and a switch that net-snmp plays, see dev/fake-unifi-switch.</summary>
public sealed class UniFiSwitchTests : IAsyncLifetime
{
    private readonly FakeUniFi _unifi = new() { SwitchIp = "127.0.0.1" };
    private IContainer _switch = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        const string name = "sockless-nexus-fake-unifi-switch:tests";
        await new ImageFromDockerfileBuilder().WithDockerfileDirectory(CommonDirectoryPath.GetSolutionDirectory(), "dev/fake-unifi-switch").WithName(name).WithDeleteIfExists(false).WithCleanUp(false).Build().CreateAsync(Ct);
        _switch = new ContainerBuilder(name).WithPortBinding("161/udp", true).WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("NET-SNMP version")).Build();
        await Task.WhenAll(_switch.StartAsync(Ct), _unifi.StartAsync());
    }

    public async ValueTask DisposeAsync()
    {
        await _switch.DisposeAsync();
        await _unifi.DisposeAsync();
    }

    private Task<Snapshot> CollectAsync(string password = "made-up-password", string user = "nexus", int? port = null) => new UniFiCollector { SnmpPort = port ?? _switch.GetMappedPublicPort("161/udp") }
        .CollectAsync(new(_unifi.Address, new Dictionary<string, string> { ["key"] = FakeUniFi.Key, ["snmpUser"] = user, ["snmpPassword"] = password }, _unifi.Fingerprint), Ct);

    private Task AnswerAsync(string rows) => _switch.CopyAsync(Encoding.UTF8.GetBytes(rows.ReplaceLineEndings("\n") + "\n"), "/srv/answers.txt", ct: Ct);

    [Fact]
    public async Task Ports_get_their_neighbours_addresses_and_VLANs()
    {
        var snapshot = await CollectAsync();
        Assert.Empty(snapshot.Problems);
        Assert.Empty(snapshot.Notes);
        var ports = snapshot.Devices[0].Interfaces.ToDictionary(i => i.Name!);
        Assert.Equal(["Management", "Port 1", "Port 2", "Port 10"], ports.Keys);
        Assert.Equal(["1: 20", "20: ", "1: 20"], new[] { "Port 1", "Port 2", "Port 10" }.Select(p => $"{ports[p].UntaggedVlan}: {string.Join(' ', ports[p].TaggedVlans)}"));
        Assert.Equal(new("00:00:5e:00:53:12", "eth0", "Port 1", "ap-hall"), Assert.Single(ports["Port 1"].Neighbours));
        Assert.Equal(["00:00:5e:00:53:12 1", "00:00:5e:00:53:21 20"], ports["Port 1"].Behind.Select(b => $"{MacAddress.Format(b.Mac)} {b.VlanId}"));
        Assert.Equal(["00:00:5e:00:53:22 20"], ports["Port 2"].Behind.Select(b => $"{MacAddress.Format(b.Mac)} {b.VlanId}"));
        Assert.Equal(60, ports["Port 10"].Behind.Count); // more than fits in one answer
        Assert.Equal((true, Poe.Delivering, 1000), (ports["Port 1"].IsUp, ports["Port 1"].Poe, ports["Port 1"].SpeedMbps)); // still from the controller
        Assert.Empty(snapshot.Devices[1].Interfaces.SelectMany(i => i.Behind)); // the access point also has a port 1
    }

    /// <summary>As some models answer: addresses as text, the older forwarding table, and no VLANs.</summary>
    [Fact]
    public async Task Other_models_answer_in_other_ways()
    {
        await AnswerAsync("""
            .1.0.8802.1.1.2.1.4.1.1.4.61.2.1|integer|4
            .1.0.8802.1.1.2.1.4.1.1.5.61.2.1|string|00-00-5E-00-53-12
            .1.3.6.1.2.1.17.4.3.1.2.0.0.94.0.83.34|integer|10
            """);
        var snapshot = await CollectAsync();
        Assert.Empty(snapshot.Problems);
        var ports = snapshot.Devices[0].Interfaces.ToDictionary(i => i.Name!);
        Assert.Equal("00-00-5E-00-53-12", Assert.Single(ports["Port 2"].Neighbours).Chassis);
        Assert.Equal("00:00:5e:00:53:22", MacAddress.Format(Assert.Single(ports["Port 10"].Behind).Mac));
        Assert.All(ports.Values, p => Assert.Null(p.UntaggedVlan));

        await AnswerAsync(".1.3.6.1.2.1.17.99.1|integer|1");
        snapshot = await CollectAsync();
        Assert.Empty(snapshot.Problems);
        Assert.Contains("sw-attic said nothing about ports", Assert.Single(snapshot.Notes));
    }

    [Theory]
    [InlineData("nexus", "another-password")]
    [InlineData("somebody", "made-up-password")]
    [InlineData("nexus", "tiny")]
    public async Task A_wrong_login_is_a_problem_and_loses_nothing_else(string user, string password)
    {
        var snapshot = await CollectAsync(password, user);
        Assert.Contains("password", Assert.Single(snapshot.Problems));
        Assert.DoesNotContain(password, snapshot.Problems[0]);
        Assert.Equal(4, snapshot.Devices.Count);
    }

    [Fact]
    public async Task A_switch_that_does_not_answer_is_explained()
    {
        var snapshot = await CollectAsync(port: 9); // nothing listens there
        Assert.Contains("None of the switches answers over SNMP", Assert.Single(snapshot.Problems));
        Assert.Equal(4, snapshot.Devices.Count);
    }
}
