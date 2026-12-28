using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Integrations.TpLink;

namespace Sockless.Nexus.Tests;

public sealed class TpLinkTests : IAsyncLifetime
{
    private readonly FakeTpLink _switch = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _switch.StartAsync();
    public ValueTask DisposeAsync() => _switch.DisposeAsync();

    private Task<Snapshot> CollectAsync(string password = FakeTpLink.Password, bool allowed = true)
    {
        var fields = new Dictionary<string, string> { ["user"] = FakeTpLink.User, ["password"] = password };
        if (allowed)
            fields["clear"] = "true";
        return new TpLinkCollector().CollectAsync(new(_switch.Address, fields, null), Ct);
    }

    [Fact]
    public async Task Reads_ports_VLANs_and_power_and_signs_out()
    {
        var snapshot = await CollectAsync();
        Assert.Empty(snapshot.Problems);
        var device = Assert.Single(snapshot.Devices);
        Assert.Equal(("device/00:00:5e:00:53:40", "sw-desk; var max_port_num = 99; {'x'}", "TP-Link", "TL-SG105PE 9.0", "Firmware 1.0.0 Build 20000101 Rel.1"), (device.Key, device.Name, device.Manufacturer, device.Model, device.Software));
        Assert.Equal(["1 Default", "20 IoT", "30 VLAN 30"], device.Vlans.Select(v => $"{v.Id} {v.Name}"));
        Assert.Equal("192.0.2.8", Assert.Single(device.Interfaces[0].Addresses).Ip.ToString());
        Assert.Equal(["Port 1 on up 1000 Delivering 1: 20", "Port 2 on up 100 On 20: ", "Port 3 off down  Off 1: ", "Port 4 on down  On 1: ", "Port 5 on up 1000  1: 20 30"],
            device.Interfaces.Skip(1).Select(p => $"{p.Name} {(p.IsEnabled == true ? "on" : "off")} {(p.IsUp == true ? "up" : "down")} {p.SpeedMbps} {p.Poe} {p.UntaggedVlan}: {string.Join(' ', p.TaggedVlans)}"));
        Assert.False(_switch.IsSignedIn);
        // It only ever asks for pages that show something.
        Assert.Equal(["GET /", "POST /logon.cgi", "GET /SystemInfoRpm.htm", "GET /PortSettingRpm.htm", "GET /Vlan8021QRpm.htm", "GET /Vlan8021QPvidRpm.htm", "GET /PoeConfigRpm.htm", "GET /Logout.htm"], _switch.Requests);
    }

    [Fact]
    public async Task A_model_without_power_or_VLANs_is_complete_too()
    {
        (_switch.Model, _switch.Name, _switch.UsesVlans) = ("TL-SG105E 5.0", "TL-SG105E", false);
        var snapshot = await CollectAsync();
        Assert.Empty(snapshot.Problems);
        var device = Assert.Single(snapshot.Devices);
        Assert.Null(device.Name);
        Assert.Empty(device.Vlans);
        Assert.All(device.Interfaces, p => Assert.Equal((null, null, 0), (p.Poe, p.UntaggedVlan, p.TaggedVlans.Count)));
    }

    [Fact]
    public async Task Nothing_is_sent_until_an_Admin_allows_it()
    {
        Assert.Contains("no encryption", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync(allowed: false))).Message);
        Assert.Empty(_switch.Requests);
    }

    /// <summary>With a switch that has no password yet, signing in would set one.</summary>
    [Theory]
    [InlineData(6, "", "no password of its own")]
    [InlineData(3, "", "Too many people")]
    [InlineData(0, "var encryptType = 1;", "newer way to sign in")]
    public async Task The_password_is_only_sent_when_the_switch_expects_it(int code, string extra, string message)
    {
        (_switch.Code, _switch.SignInExtra) = (code, extra);
        Assert.Contains(message, (await Assert.ThrowsAsync<SourceException>(() => CollectAsync())).Message);
        Assert.DoesNotContain(_switch.Requests, r => r.StartsWith("POST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_wrong_password_is_tried_once()
    {
        var error = await Assert.ThrowsAsync<SourceException>(() => CollectAsync("another-password"));
        Assert.Contains("refused the user or password", error.Message);
        Assert.DoesNotContain("another-password", error.ToString());
        Assert.Single(_switch.Requests, r => r.StartsWith("POST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_can_not_be_read_makes_it_partial_or_fails()
    {
        _switch.LosesSessionAt = "PoeConfigRpm.htm";
        var snapshot = await CollectAsync();
        Assert.Contains("one person at a time", Assert.Single(snapshot.Problems));
        Assert.Equal(6, Assert.Single(snapshot.Devices).Interfaces.Count);

        _switch.LosesSessionAt = null;
        _switch.Pages["Vlan8021QRpm.htm"] = "<script>var qvlan_ds = {state:1,vids:[1,20],count:2,tagMbrs:[0x0],untagMbrs:[0x1]};</script>";
        Assert.Contains("VLANs: ", Assert.Single((await CollectAsync()).Problems));

        // Without its ports, they would look gone.
        _switch.Pages["PortSettingRpm.htm"] = "<script>var max_port_num = 5; var all_info = {state:[1,1],spd_act:[6,6]};</script>";
        await Assert.ThrowsAsync<SourceException>(() => CollectAsync());
        Assert.False(_switch.IsSignedIn);
    }

    [Theory]
    [InlineData("sw.example.com", "http://sw.example.com:80/")]
    [InlineData("http://192.0.2.8:8080/x", "http://192.0.2.8:8080/")]
    [InlineData("https://192.0.2.8", null)]
    [InlineData("http://me:secret@192.0.2.8", null)]
    public void Addresses(string text, string? expected) => Assert.Equal(expected, new TpLinkCollector().ParseAddress(text));

    [Theory]
    [InlineData("var a = [1,2")]
    [InlineData("var a = {b:'")]
    [InlineData("var a = '\\")]
    [InlineData("var a = [[[[[[[[[[[[1]]]]]]]]]]]];")]
    [InlineData("var a =")]
    [InlineData("var a = 99999999999999999999;")]
    public void Broken_pages_have_no_value(string text) => Assert.False(SwitchPage.Read(text).Has("a"));
}
