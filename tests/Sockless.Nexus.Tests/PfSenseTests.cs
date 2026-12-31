using System.Net.NetworkInformation;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.PfSense;

namespace Sockless.Nexus.Tests;

/// <summary>The real scripts, over real SSH, against pfSense's own PHP code. Only what FreeBSD provides is replaced.</summary>
public sealed class PfSenseTests(PfSenseFixture fixture)
{
    private static readonly PfSenseCollector Collector = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DeviceFact Of(Snapshot snapshot, string mac) => snapshot.Devices.Single(d => d.Key == "mac/" + mac);

    [Theory]
    [InlineData(PfSenseFixture.Old, "pfSense 2.7.2-RELEASE")]
    [InlineData(PfSenseFixture.New, "pfSense 2.9.0-DEVELOPMENT")]
    public async Task Interfaces_leases_reservations_and_neighbours_are_read(string commit, string software)
    {
        await using var pfsense = await fixture.StartAsync(commit);
        var snapshot = await Collector.CollectAsync(await pfsense.ConnectionAsync(), Ct);

        Assert.Empty(snapshot.Problems);
        var firewall = snapshot.Devices.Single(d => d.IsWhole);
        Assert.Equal(("fw", DeviceKind.Router, software), (firewall.Name, firewall.Kind, firewall.Software));
        Assert.Equal(["WAN (em0)", "LAN (em1)", "IoT (em1.20)"], firewall.Interfaces.Select(i => i.Name));
        Assert.Equal([true, false, false], firewall.Interfaces.Select(i => i.IsUpstream));
        Assert.Equal(["198.51.100.0/24  ", "192.0.2.0/25  192.0.2.1", "192.0.2.128/25 20 192.0.2.129"], snapshot.Networks.Select(n => $"{n.Prefix} {n.VlanId} {n.Gateway}"));
        Assert.Equal(["", "192.0.2.50-192.0.2.99", "192.0.2.150-192.0.2.199"], snapshot.Networks.Select(n => string.Join(" ", n.Pools!.Select(p => $"{p.First}-{p.Last}"))));

        // One device each: with a reservation, with a lease, and one that is only a neighbour. Not the expired lease, not the firewall itself.
        Assert.Equal(4, snapshot.Devices.Count);
        var (nas, laptop, phone) = (Of(snapshot, "00:00:5e:00:53:01"), Of(snapshot, "00:00:5e:00:53:02"), Of(snapshot, "02:00:00:00:00:77"));
        Assert.Equal(("nas-1", Assignment.Reservation), (nas.Name, nas.Interfaces[0].Addresses[0].Assignment));
        Assert.NotNull(nas.Interfaces[0].Addresses[0].LastSeenAt); // it is in the ARP table
        Assert.Equal(("laptop", Assignment.Lease), (laptop.Name, laptop.Interfaces[0].Addresses[0].Assignment));
        Assert.Equal((null, Assignment.Unknown), (phone.Name, phone.Interfaces[0].Addresses[0].Assignment));

        // Reading changed nothing.
        Assert.Equal("0", (await pfsense.RunAsync("ls /cf/conf/backup | wc -l")).Trim());
    }

    [Theory]
    [InlineData(PfSenseFixture.Old, "/tmp/kea4-ctrl-socket")]
    [InlineData(PfSenseFixture.New, "/var/run/kea/kea4-ctrl-socket")]
    public async Task Leases_of_kea_are_read(string commit, string socket)
    {
        await using var pfsense = await fixture.StartAsync(commit);
        await pfsense.RunAsync("sed -i 's#<dhcpd>#<dhcpbackend>kea</dhcpbackend><dhcpd>#' /cf/conf/config.xml");
        var connection = await pfsense.ConnectionAsync();
        Assert.Contains("leases can not be read", Assert.Single((await Collector.CollectAsync(connection, Ct)).Problems));

        await pfsense.WriteAsync("/fake/kea.json", $$$"""{"arguments":{"leases":[{"ip-address":"192.0.2.70","hw-address":"00:00:5e:00:53:07","hostname":"tablet","client-id":"","subnet-id":1,"cltt":{{{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}}},"valid-lft":7200,"state":0},{"ip-address":"192.0.2.71","hw-address":"00:00:5e:00:53:08","hostname":"old","client-id":"","subnet-id":1,"cltt":1700000000,"valid-lft":7200,"state":0}]},"result":0}""");
        await pfsense.RunAsync($"(/fake/bin/fake-kea {socket} >/dev/null 2>&1 &) ; for i in 1 2 3 4 5 6 7 8 9 10; do [ -S {socket} ] && break; sleep 0.2; done; chmod 666 {socket}");
        var snapshot = await Collector.CollectAsync(connection, Ct);
        Assert.Empty(snapshot.Problems);
        Assert.Equal(("tablet", Assignment.Lease), (Of(snapshot, "00:00:5e:00:53:07").Name, Of(snapshot, "00:00:5e:00:53:07").Interfaces[0].Addresses[0].Assignment));
        Assert.DoesNotContain(snapshot.Devices, d => d.Name == "old");
    }

    [Fact]
    public async Task Problems_with_the_connection_are_explained()
    {
        await using var pfsense = await fixture.StartAsync(PfSenseFixture.New);
        var connection = await pfsense.ConnectionAsync();

        var changed = await Assert.ThrowsAsync<UntrustedSourceException>(() => Collector.CollectAsync(connection with { Pin = "SHA256:other" }, Ct));
        Assert.Contains("not the one that was accepted", changed.Message);
        var refused = await Assert.ThrowsAsync<SourceException>(() => Collector.CollectAsync(connection with { Fields = new Dictionary<string, string>(connection.Fields) { [SshKey.Field] = SshKey.Create() } }, Ct));
        Assert.Contains("refused the sign-in", refused.Message);
        var noSudo = await Assert.ThrowsAsync<SourceException>(async () => await Collector.CollectAsync(await pfsense.ConnectionAsync("nosudo"), Ct));
        Assert.Contains("sudo", noSudo.Message);
        await pfsense.RunAsync("rm /usr/local/bin/sudo");
        Assert.Contains("sudo package is not installed", (await Assert.ThrowsAsync<SourceException>(() => Collector.CollectAsync(connection, Ct))).Message);
        var closed = await Assert.ThrowsAsync<SourceException>(() => Collector.CollectAsync(connection with { Address = "ssh://127.0.0.1:9/" }, Ct));
        Assert.Contains("can't be reached", closed.Message);
    }

    [Theory]
    [InlineData("fw.example.com", "ssh://fw.example.com:22/")]
    [InlineData("192.0.2.1:2222", "ssh://192.0.2.1:2222/")]
    [InlineData("root@192.0.2.1", null)]
    [InlineData("https://192.0.2.1", null)]
    [InlineData("a b", null)]
    public void Addresses_are_read_as_people_write_them(string text, string? expected) => Assert.Equal(expected, PinnedSsh.ParseAddress(text));

    [Fact]
    public void Manufacturers_are_found_by_the_longest_prefix()
    {
        Assert.Contains("Raspberry Pi", Manufacturers.Find(PhysicalAddress.Parse("B827EB000001")));
        Assert.Null(Manufacturers.Find(PhysicalAddress.Parse("020000000001")));
        Assert.Null(Manufacturers.Find(null));
    }
}
