using System.Net;
using System.Net.NetworkInformation;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Tests;

/// <summary>What else is gone when a device goes down.</summary>
public sealed class OutageTests
{
    private readonly List<Device> _devices = [];
    private readonly List<Link> _links = [];
    private readonly List<Cable> _cables = [];
    private readonly HashSet<Guid> _stopped = [];

    private Device Add(string name, DeviceKind kind, Device? on = null, Device? host = null, int ports = 0)
    {
        var device = new Device { ParentId = host?.Id };
        (device.Entered.Name, device.Entered.Kind) = (name, kind);
        for (var i = 1; i <= ports; i++)
            device.Interfaces.Add(new() { DeviceId = device.Id, Name = $"p{i}" });
        _devices.Add(device);
        if (on is not null)
            _links.Add(new() { DeviceId = device.Id, UplinkId = on.Id });
        return device;
    }

    private void Power(Device device, Device from) => _cables.Add(new() { Kind = CableKind.Power, FromId = device.Id, ToId = from.Id });
    private Outage Without(Device down, params SourceRecord[] records) => new(down, _devices, new(_devices, records, _links), _cables, _stopped);
    private static string Names(IEnumerable<Loss> losses) => string.Join(" ", losses.Select(l => l.Device.Name));

    /// <summary>A second way between two devices, which a person can't enter.</summary>
    private static SourceRecord Neighbour(Device device, int port, Device other)
    {
        other.Interfaces.Add(new() { DeviceId = other.Id, Name = "own", Mac = PhysicalAddress.Parse("00005E005301") });
        return new() { SourceId = Guid.NewGuid(), Key = device.Name, DeviceId = device.Id, Facts = new(device.Name) { Interfaces = [new($"p{port}") { Neighbours = [new("00:00:5e:00:53:01", null, null, null)] }] } };
    }

    [Fact]
    public void Guests_go_first_and_what_carries_the_router_goes_last()
    {
        var edge = Add("edge", DeviceKind.Server);
        Add("fw", DeviceKind.Router, host: edge);
        Add("web", DeviceKind.VirtualMachine, host: edge);
        var pve = Add("pve", DeviceKind.Server);
        var docker = Add("docker", DeviceKind.VirtualMachine, host: pve);
        Add("app", DeviceKind.Container, host: docker);
        Add("desk", DeviceKind.Computer);
        Add("nas", DeviceKind.Storage);
        Add("sw", DeviceKind.Switch);
        string Order() => string.Join(" | ", ShutdownOrder.Of(_devices).Select(step => string.Join(" ", step.Select(d => d.Name))));
        Assert.Equal("app web | docker | desk | pve | nas | fw | edge", Order());

        // People can say that two machines run on each other. Then there is no right order, but there is an answer.
        pve.ParentId = docker.Id;
        Assert.Contains("nas | fw | edge", Order());
    }

    [Fact]
    public void A_switch_takes_what_is_only_behind_it()
    {
        var fw = Add("fw", DeviceKind.Router);
        var core = Add("core", DeviceKind.Switch, fw);
        var desk = Add("desk", DeviceKind.Switch, core);
        var host = Add("pve", DeviceKind.Server, desk);
        Add("vm", DeviceKind.VirtualMachine, host: host);
        Add("nas", DeviceKind.Storage, core);
        var phone = Add("phone", DeviceKind.Phone, desk);
        phone.IsTransient = true;
        Add("lost", DeviceKind.Printer);

        var outage = Without(desk);
        Assert.Empty(outage.Off);
        Assert.Equal("pve vm", Names(outage.CutOff));
        Assert.All(outage.CutOff, l => Assert.Equal((LossKind.Network, desk), (l.Kind, l.Cause)));
        Assert.Equal(1, outage.Phones);
        Assert.Empty(outage.Routers);
        Assert.Equal("lost", Assert.Single(outage.Unplaced).Name);

        // The rest still has a network, only without a router.
        outage = Without(fw);
        Assert.Empty(outage.CutOff);
        Assert.Equal("fw", Assert.Single(outage.Routers).Name);

        // Nothing holds the others together any more.
        Assert.Equal("desk nas pve vm", Names(Without(core).CutOff));
        Assert.Empty(Without(_devices.Single(d => d.Name == "nas")).CutOff);
    }

    [Fact]
    public void A_second_way_keeps_the_network_but_not_one_through_a_server()
    {
        var fw = Add("fw", DeviceKind.Router);
        var a = Add("a", DeviceKind.Switch, fw);
        var b = Add("b", DeviceKind.Switch, fw, ports: 1);
        var c = Add("c", DeviceKind.Switch, a);
        Add("nas", DeviceKind.Storage, c);
        Assert.Equal("c nas", Names(Without(a).CutOff));
        Assert.Empty(Without(a, Neighbour(b, 1, c)).CutOff);

        // A server with a cable in both.
        var server = Add("server", DeviceKind.Server, c);
        c.Interfaces.Clear();
        Assert.Equal("c nas", Names(Without(a, Neighbour(b, 1, server)).CutOff));
    }

    [Fact]
    public void Power_and_hosts_go_step_by_step()
    {
        var sw = Add("sw", DeviceKind.Switch);
        var (strip, ups) = (Add("strip", DeviceKind.PowerStrip), Add("ups", DeviceKind.Ups));
        var (host, nas) = (Add("pve", DeviceKind.Server, sw), Add("nas", DeviceKind.Storage, sw));
        Add("vm", DeviceKind.VirtualMachine, host: host);
        _stopped.Add(Add("old", DeviceKind.VirtualMachine, host: host).Id);
        Power(ups, strip);
        Power(host, ups);
        Power(nas, ups);
        Power(nas, strip);

        var outage = Without(ups);
        Assert.Equal("pve vm", Names(outage.Off));
        Assert.Equal([1, 2], outage.Off.Select(l => l.Step));
        Assert.DoesNotContain(outage.Off, l => l.AfterBattery);
        Assert.Equal((nas, 1, 2), Assert.Single(outage.Weakened));

        // With two supplies it goes with the last one.
        outage = Without(strip);
        Assert.Equal("ups nas pve vm", Names(outage.Off));
        Assert.All(outage.Off, l => Assert.Equal([ups.Id], l.Batteries));
        Assert.DoesNotContain(ups, Without(host).Unplaced); // it needs no network
        Assert.Equal((LossKind.Power, ups), (outage.Off[1].Kind, outage.Off[1].Cause));
        Assert.Empty(outage.Weakened);

        // Without power, the switch takes the others from the network.
        Power(sw, strip);
        var desk = Add("desk", DeviceKind.Computer, sw);
        Assert.Equal((desk, sw, 2), Without(strip).CutOff.Select(l => (l.Device, l.Cause, l.Step)).Single());
    }

    [Fact]
    public void Power_over_the_network_cable_counts_too()
    {
        var sw = Add("sw", DeviceKind.Switch, Add("fw", DeviceKind.Router), ports: 1);
        var ap = Add("ap", DeviceKind.AccessPoint);
        sw.Interfaces[0].Poe = Poe.Delivering;
        _links.Add(new() { DeviceId = ap.Id, UplinkId = sw.Id, UplinkInterfaceId = sw.Interfaces[0].Id });
        Add("tv", DeviceKind.Other, ap);
        var outage = Without(sw);
        Assert.Equal((ap, LossKind.PowerOverNetwork), outage.Off.Select(l => (l.Device, l.Kind)).Single());
        Assert.Equal("tv", Names(outage.CutOff));

        Power(ap, Add("strip", DeviceKind.PowerStrip));
        outage = Without(sw);
        Assert.Empty(outage.Off);
        Assert.Equal("ap tv", Names(outage.CutOff));
    }

    [Fact]
    public void A_patch_panel_takes_the_cables_through_it()
    {
        var sw = Add("sw", DeviceKind.Switch, Add("fw", DeviceKind.Router), ports: 2);
        var (nas, tv, panel) = (Add("nas", DeviceKind.Storage, sw, ports: 1), Add("tv", DeviceKind.Other, sw), Add("panel", DeviceKind.PatchPanel, ports: 2));
        void Cable(Device from, int port, Device to, int toPort) => _cables.Add(new() { Kind = CableKind.Network, FromId = from.Id, FromInterfaceId = from.Interfaces[port].Id, ToId = to.Id, ToInterfaceId = to.Interfaces[toPort].Id });
        Cable(sw, 0, panel, 0);
        Cable(panel, 0, nas, 0);
        Cable(sw, 1, panel, 1); // ends there
        var loss = Assert.Single(Without(panel).CutOff);
        Assert.Equal((nas, panel), (loss.Device, loss.Cause));
        Assert.DoesNotContain(tv, Without(panel).CutOff.Select(l => l.Device));
    }

    [Fact]
    public void A_port_that_goes_off_only_takes_what_is_on_it()
    {
        var sw = Add("sw", DeviceKind.Switch, Add("fw", DeviceKind.Router), ports: 2);
        var (ap, nas) = (Add("ap", DeviceKind.AccessPoint), Add("nas", DeviceKind.Storage));
        void Plug(Device device, int port) => _links.Add(new() { DeviceId = device.Id, UplinkId = sw.Id, UplinkInterfaceId = sw.Interfaces[port].Id });
        Plug(ap, 0);
        Plug(nas, 1);
        Add("tv", DeviceKind.Other, ap);
        sw.Interfaces[0].Poe = Poe.Delivering;
        Outage Off(int port) => new(sw, _devices, new(_devices, [], _links), _cables, _stopped, sw.Interfaces[port].Id);

        var outage = Off(0);
        Assert.Equal(("ap", "tv"), (Names(outage.Off), Names(outage.CutOff)));
        Assert.False(outage.IsGone(sw.Id));
        Assert.Equal(("", "nas"), (Names(Off(1).Off), Names(Off(1).CutOff)));

        // With power of its own it stays on, with less behind it.
        Power(ap, Add("strip", DeviceKind.PowerStrip));
        outage = Off(0);
        Assert.Equal(("", "ap tv"), (Names(outage.Off), Names(outage.CutOff)));
        Assert.Equal((ap, 1, 2), Assert.Single(outage.Weakened));
    }

    /// <summary>The list of weak points only works out these, so leaving one out would hide it.</summary>
    [Fact]
    public void Whatever_takes_something_with_it_counts_as_needed()
    {
        var core = Add("core", DeviceKind.Switch, Add("fw", DeviceKind.Router), ports: 1);
        var (strip, converter) = (Add("strip", DeviceKind.PowerStrip), Add("converter", DeviceKind.Other, core));
        var host = Add("pve", DeviceKind.Server, core);
        Add("vm", DeviceKind.VirtualMachine, host: host);
        Add("tv", DeviceKind.Other, converter);
        Power(host, strip);

        // An injector that is plugged into what it gives power to.
        var injector = Add("injector", DeviceKind.Other, ports: 1);
        injector.Interfaces[0].Poe = Poe.Delivering;
        var camera = Add("camera", DeviceKind.Camera);
        _links.Add(new() { DeviceId = injector.Id, InterfaceId = injector.Interfaces[0].Id, UplinkId = camera.Id });

        var needed = Outage.Needed(_devices, new(_devices, [], _links), _cables);
        foreach (var device in _devices)
            if (Without(device) is var outage && outage.Off.Count + outage.CutOff.Count + outage.Routers.Count > 0)
                Assert.Contains(device.Id, needed);
        Assert.Contains(injector.Id, needed);
        Assert.DoesNotContain(_devices.Single(d => d.Name == "tv").Id, needed);
    }

    [Fact]
    public void Rings_of_power_and_retired_devices_do_no_harm()
    {
        var (a, b, old) = (Add("a", DeviceKind.PowerStrip), Add("b", DeviceKind.PowerStrip), Add("old", DeviceKind.Ups));
        old.Status = DeviceStatus.Retired;
        Power(a, b);
        Power(b, a);
        Power(b, old);
        Assert.Equal("b", Names(Without(a).Off));
    }
}

public sealed class OutagePageTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    [Fact]
    public void A_preview_names_what_is_further_away_and_not_twice()
    {
        var devices = new List<Device>();
        Device Make(string name, DeviceKind kind, Device? host = null)
        {
            var device = new Device { ParentId = host?.Id };
            (device.Entered.Name, device.Entered.Kind) = (name, kind);
            devices.Add(device);
            return device;
        }
        var host = Make("pve", DeviceKind.Server);
        var vm = Make("vm", DeviceKind.VirtualMachine, host);
        for (var i = 1; i <= 12; i++)
            Make($"c{i:00}", DeviceKind.Container, vm);
        var site = new Site { Key = "1", Facts = new("1") { Hostnames = ["a.example.com"] } };
        var entry = new ExposureReader.Entry(site, null, new("", SiteAccess.Unknown, null), null, new("http://a", "") { Device = vm });
        var read = new OutageReader.Result(new(new(devices, [], []), devices.ToDictionary(d => d.Id), []), [], [], [], new([site], [], new([], devices)), [entry, entry with { Path = "/b" }]);
        Assert.Equal(["Off until it is back: c01, c02, c03, c04, c05, c06, c07, c08, c09, c10 and 2 more.", "Sites that stop until it is back: a.example.com."], OutageLines.Stop(host, read, isShort: true));
        Assert.Empty(OutageLines.For(new SetGuestPower("vm", true), vm, new() { Name = "s" }, read));
        Assert.Equal(["Sites that stop: a.example.com."], OutageLines.For(new SetGuestPower("vm", false), vm, new() { Name = "s" }, read));
    }

    [Fact]
    public async Task The_page_shows_what_stops_to_everyone_who_is_signed_in()
    {
        await _app.ReadyAsync();
        Device Make(string name, DeviceKind kind, Device? host = null)
        {
            var device = new Device { ParentId = host?.Id };
            (device.Entered.Name, device.Entered.Kind) = (name, kind);
            return device;
        }
        var host = Make("pve <1>", DeviceKind.Server);
        host.Interfaces.Add(new() { DeviceId = host.Id, Name = "eth0", Addresses = { new() { Ip = IPAddress.Parse("192.0.2.5") } } });
        var (vm, ups, old) = (Make("vm", DeviceKind.VirtualMachine, host), Make("ups", DeviceKind.Ups), Make("old", DeviceKind.Server));
        old.Status = DeviceStatus.Retired;
        var source = new Source { Name = "Gate", Kind = SourceKind.Gate };
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            db.AddRange(host, vm, ups, old, source);
            db.Add(new Cable { Kind = CableKind.Power, FromId = host.Id, ToId = ups.Id });
            db.Add(new Protection { DeviceId = vm.Id, IsNexus = true });
            db.Add(new Site { SourceId = source.Id, Key = "1", Facts = new("1") { Name = "Hypervisor", Hostnames = ["pve.example.com"], IsEnabled = true, Backend = "https://192.0.2.5:8006" } });
            await db.SaveChangesAsync(Ct);
        }

        var url = $"/devices/{ups.Id}/outage";
        Assert.Equal("/sign-in", (await _app.Browser().GetAsync(url, Ct)).Headers.Location?.AbsolutePath);

        var viewer = await _app.SignedInAsync(Role.Viewer);
        Assert.Contains(url, await viewer.GetStringAsync($"/devices/{ups.Id}", Ct));
        var html = await viewer.GetStringAsync(url, Ct);
        Assert.Contains("pve &lt;1&gt;", html);
        Assert.Contains("Gets its power from", html);
        Assert.Contains("Runs on", html);
        Assert.Contains("pve.example.com", html);
        Assert.Contains("Nexus itself is gone too", html);
        Assert.Contains("To shut it down on purpose", html);

        // Behind a UPS it takes as long as the battery lasts.
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            var strip = Make("strip", DeviceKind.PowerStrip);
            var agent = new Source { Name = "server-1", Kind = SourceKind.Agent };
            db.AddRange(strip, agent, new Cable { Kind = CableKind.Power, FromId = ups.Id, ToId = strip.Id });
            db.Add(new SourceRecord { SourceId = agent.Id, Key = "ups/nut:rack", DeviceId = ups.Id, Facts = new("ups/nut:rack") { Ups = new("nut:rack", PowerFrom.Mains) { RuntimeSeconds = 1400 } } });
            await db.SaveChangesAsync(Ct);
            Assert.Contains("which takes about 23 minutes at its present load", await viewer.GetStringAsync($"/devices/{strip.Id}/outage", Ct));
            db.Remove(strip);
            await db.SaveChangesAsync(Ct);
        }

        // The one that takes the most comes first, and what nothing needs is left out.
        var list = await viewer.GetStringAsync("/topology/weak-points", Ct);
        int At(Device device) => list.IndexOf($"/devices/{device.Id}/outage", StringComparison.Ordinal);
        Assert.InRange(At(ups), 1, At(host));
        Assert.Equal((-1, -1), (At(vm), At(old)));
        Assert.Contains("Takes Nexus", list);

        Assert.Contains("Nothing else that Nexus knows of needs it", await viewer.GetStringAsync($"/devices/{vm.Id}/outage", Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/devices/{old.Id}/outage", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/devices/{Guid.NewGuid()}/outage", Ct)).StatusCode);
    }
}
