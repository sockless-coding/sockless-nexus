using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Integrations.UniFi;

namespace Sockless.Nexus.Tests;

public sealed class UniFiTests : IAsyncLifetime
{
    private readonly FakeUniFi _unifi = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _unifi.StartAsync();
    public ValueTask DisposeAsync() => _unifi.DisposeAsync();

    private Task<Snapshot> CollectAsync(string key = FakeUniFi.Key) =>
        new UniFiCollector().CollectAsync(new(_unifi.Address, new Dictionary<string, string> { ["key"] = key }, _unifi.Fingerprint), Ct);

    [Theory]
    [InlineData(200)]
    [InlineData(1)] // every list in many pages
    public async Task Devices_ports_networks_and_clients_are_read(int page)
    {
        _unifi.PageLimit = page;
        var snapshot = await CollectAsync();
        Assert.Empty(snapshot.Problems);
        Assert.Equal(["device/00:00:5e:00:53:11", "device/00:00:5e:00:53:12", "client/00:00:5e:00:53:21", "client/00:00:5e:00:53:22"], snapshot.Devices.Select(d => d.Key));

        var (sw, ap, tv, unnamed) = (snapshot.Devices[0], snapshot.Devices[1], snapshot.Devices[2], snapshot.Devices[3]);
        Assert.Equal((DeviceKind.Switch, "Firmware 7.0.1", true, null), (sw.Kind, sw.Software, sw.IsWhole, sw.UplinkKey));
        Assert.Equal(["Management  ", "Port 1 True Delivering", "Port 2 False Off", "Port 10 True "], sw.Interfaces.Select(i => $"{i.Name} {i.IsUp} {i.Poe}"));
        Assert.Equal([new(1, "Main"), new(20, "IoT")], sw.Vlans);
        Assert.Equal((DeviceKind.AccessPoint, sw.Key), (ap.Kind, ap.UplinkKey));
        Assert.Equal(["Management", "Port 1", "Radio 2.4 GHz", "Radio 5 GHz"], ap.Interfaces.Select(i => i.Name));
        Assert.Equal(("tv", ap.Key, true, false), (tv.Name, tv.UplinkKey, tv.IsWireless, tv.IsWhole));
        Assert.Equal((null, sw.Key, false), (unnamed.Name, unnamed.UplinkKey, unnamed.IsWireless)); // called by its address only
        Assert.Equal(["192.0.2.0/24 1 192.0.2.1"], snapshot.Networks.Select(n => $"{n.Prefix} {n.VlanId} {n.Gateway}"));
        Assert.All(_unifi.Requests, r => Assert.StartsWith("GET ", r));
    }

    [Fact]
    public async Task Failures_are_partial_or_explained()
    {
        Assert.Contains("refused the sign-in", (await Assert.ThrowsAnyAsync<SourceException>(() => CollectAsync("wrong"))).Message);
        _unifi.FailsAt = "/clients";
        var snapshot = await CollectAsync();
        Assert.StartsWith("Clients: It answered 503", Assert.Single(snapshot.Problems));
        Assert.Equal(2, snapshot.Devices.Count);
        _unifi.FailsAt = "000000000001"; // the details of one device
        snapshot = await CollectAsync();
        Assert.StartsWith("sw-attic:", Assert.Single(snapshot.Problems));
        Assert.Equal(4, snapshot.Devices.Count);
    }

    [Theory]
    [InlineData("Port 2", "Port 10")]
    [InlineData("ge-0/0/9", "ge-0/0/10")]
    public void Ports_sort_by_number(string first, string second) => Assert.True(string.CompareOrdinal(Labels.SortKey(first), Labels.SortKey(second)) < 0);
}
