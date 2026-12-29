using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Integrations.Proxmox;
using Sockless.Nexus.Integrations.UniFi;

namespace Sockless.Nexus.Tests;

/// <summary>Changes through Proxmox and UniFi: the calls themselves, and then the whole way from the pages.</summary>
public sealed class ControllerChangeTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Ap = "device/00:00:5e:00:53:12", Switch = "device/00:00:5e:00:53:11";
    private readonly FakeProxmox _proxmox = new();
    private readonly FakeUniFi _unifi = new();
    private readonly FakeGuest _web = new(100, "web") { Tags = "b;a" }, _dns = new(103, "dns") { Type = "lxc" };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _proxmox.Guests.AddRange([_web, _dns]);
        await _proxmox.StartAsync();
        await _unifi.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _proxmox.DisposeAsync();
        await _unifi.DisposeAsync();
    }

    private Dictionary<string, string> ProxmoxFields => new() { ["token"] = FakeProxmox.Token, ["secret"] = FakeProxmox.Secret, ["changeToken"] = FakeProxmox.ChangeToken, ["changeSecret"] = FakeProxmox.ChangeSecret };
    private SourceConnection Proxmox => new(_proxmox.Address, ProxmoxFields, _proxmox.Fingerprint);
    private SourceConnection UniFi => new(_unifi.Address, new Dictionary<string, string> { ["key"] = FakeUniFi.Key }, _unifi.Fingerprint);
    private string Web => $"qemu/100/{_web.Uuid}";
    private string Dns => $"lxc/103/{_dns.Mac}";

    private static string Show(ChangePlan plan) => string.Join("; ", plan.Values.Select(v => $"{v.What}: {v.Now} > {v.After}"));
    private static async Task<string> RefusedAsync(Func<Task> action) => (await Assert.ThrowsAsync<ChangeRefusedException>(action)).Message;

    private static async Task<ChangePlan> MakeAsync(IChanger changer, SourceConnection connection, ChangeRequest request)
    {
        var plan = await changer.PlanAsync(connection, request, Ct);
        await using var applied = await changer.ApplyAsync(connection, request, plan, Ct);
        Assert.Null(applied.Problem);
        if (!request.IsAction)
            Assert.True((await changer.PlanAsync(connection, request, Ct)).IsDone);
        return plan;
    }

    [Fact]
    public async Task Proxmox_machines_are_changed_and_put_back()
    {
        var changer = new ProxmoxChanger();
        (ChangeRequest, string)[] changes =
        [
            (new SetGuestPower(Web, false), "Power: On > Off"),
            (new SetGuestName(Web, "web-2.example.com"), "Name: web > web-2.example.com"),
            (new SetGuestName(Dns, "dns-2"), "Name: dns > dns-2"),
            (new SetGuestTags(Web, ["new", "a"]), "Tags: a, b > a, new"),
            (new SetGuestTags(Web, []), "Tags: a, b > "),
        ];
        foreach (var (request, expected) in changes)
        {
            var plan = await MakeAsync(changer, Proxmox, request);
            Assert.Equal(expected, Show(plan));
            await MakeAsync(changer, Proxmox, plan.Undo!);
        }
        Assert.Equal(("running", "web", "dns", "a;b"), (_web.Status, _web.Name, _dns.Name, _web.Tags));

        // One that ignores the request stays on, and there is nothing to take back.
        _web.IsStubborn = true;
        var off = await changer.PlanAsync(Proxmox, new SetGuestPower(Web, false), Ct);
        await using var applied = await changer.ApplyAsync(Proxmox, new SetGuestPower(Web, false), off, Ct);
        Assert.Contains("got timeout", applied.Problem);
        var before = _proxmox.Requests.Count(r => r.StartsWith("POST"));
        await applied.UndoAsync(Ct);
        Assert.Equal(before, _proxmox.Requests.Count(r => r.StartsWith("POST")));
    }

    [Fact]
    public async Task Proxmox_machines_are_left_alone_when_something_is_not_right()
    {
        var changer = new ProxmoxChanger();
        var request = new SetGuestName(Web, "x");
        Task<string> PlanRefusedAsync(ChangeRequest change) => RefusedAsync(() => changer.PlanAsync(Proxmox, change, Ct));

        Assert.Contains("no token for changes", await RefusedAsync(() => changer.PlanAsync(Proxmox with { Fields = new Dictionary<string, string> { ["token"] = FakeProxmox.Token } }, request, Ct)));
        Assert.Contains("letters, digits", await PlanRefusedAsync(new SetGuestName(Web, "a b")));
        Assert.Contains("letters, digits", await PlanRefusedAsync(new SetGuestName(Web, "x\n")));
        Assert.Contains("tag", await PlanRefusedAsync(new SetGuestTags(Web, ["a;b"])));
        Assert.Contains("doesn't see this machine", await PlanRefusedAsync(new SetGuestName("qemu/999/x", "x")));
        _web.IsManaged = true;
        Assert.Contains("High availability", await PlanRefusedAsync(new SetGuestPower(Web, false)));
        _web.Lock = "backup";
        Assert.Contains("(backup)", await PlanRefusedAsync(request));
        _web.Lock = null;

        var plan = await changer.PlanAsync(Proxmox, request, Ct);
        // The token that reads can't change anything.
        var reading = Proxmox with { Fields = new Dictionary<string, string> { ["changeToken"] = FakeProxmox.Token, ["changeSecret"] = FakeProxmox.Secret } };
        Assert.Contains("doesn't have the right", await RefusedAsync(() => changer.ApplyAsync(reading, request, plan, Ct)));
        _proxmox.LosesAnswers = true;
        Assert.IsNotType<ChangeRefusedException>(await Assert.ThrowsAnyAsync<SourceException>(() => changer.ApplyAsync(Proxmox, request, plan, Ct))); // nobody knows
        Assert.Equal("x", _web.Name);
        _proxmox.LosesAnswers = false;
        Assert.Contains("no longer as the preview", await RefusedAsync(() => changer.ApplyAsync(Proxmox, new SetGuestName(Web, "y"), plan, Ct)));
        var old = Web;
        _web.Uuid = Guid.NewGuid();
        Assert.Contains("Another machine has this number", await PlanRefusedAsync(new SetGuestName(old, "y")));
        _proxmox.Release = "10.0";
        Assert.Contains("never tested on Proxmox VE 10.0", await PlanRefusedAsync(request));
    }

    [Fact]
    public async Task UniFi_restarts_cycles_power_and_adds_vlans()
    {
        var changer = new UniFiChanger();
        Task<string> PlanRefusedAsync(ChangeRequest change) => RefusedAsync(() => changer.PlanAsync(UniFi, change, Ct));

        Assert.Null((await MakeAsync(changer, UniFi, new RestartAccessPoint(Ap))).Undo);
        await MakeAsync(changer, UniFi, new PowerCyclePort(Switch, "Port 1"));
        Assert.Equal(["RESTART 11111111-0000-4000-8000-000000000002", "POWER_CYCLE 1"], _unifi.Done);
        Assert.Contains("gives no power", await PlanRefusedAsync(new PowerCyclePort(Switch, "Port 2")));
        Assert.Contains("gives no power", await PlanRefusedAsync(new PowerCyclePort(Switch, "Port 99")));
        Assert.Contains("is an access point and nothing else", await PlanRefusedAsync(new RestartAccessPoint(Switch)));
        Assert.Contains("any more", await PlanRefusedAsync(new RestartAccessPoint("device/00:00:5e:00:53:99")));

        var added = await MakeAsync(changer, UniFi, new SetVlan(Switch, 40, "lab"));
        Assert.Equal(("VLAN 40:  > lab", (40, "lab")), (Show(added), _unifi.Added.Values.Single()));
        Assert.Contains("called IoT", await PlanRefusedAsync(new SetVlan(Switch, 20, "lab2")));
        Assert.Contains("called lab already", await PlanRefusedAsync(new SetVlan(Switch, 41, "lab")));
        Assert.Contains("2 to 4000", await PlanRefusedAsync(new SetVlan(Switch, 1, null)));
        _unifi.InUse = true;
        Assert.Contains("in use: WIFI", await PlanRefusedAsync(added.Undo!));
        _unifi.InUse = false;
        await MakeAsync(changer, UniFi, added.Undo!);
        Assert.Empty(_unifi.Added);
        _unifi.Version = "11.0.1";
        Assert.Contains("never tested on UniFi Network 11.0.1", await PlanRefusedAsync(new RestartAccessPoint(Ap)));
    }

    [Fact]
    public async Task From_the_pages_with_everything_that_protects()
    {
        await using var app = new NexusApp(postgres.NewDatabase());
        await app.ReadyAsync();
        async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
        }
        var vault = app.Services.GetRequiredService<SecretVault>();
        Source[] sources =
        [
            new() { Name = "hypervisor", Kind = SourceKind.Proxmox, Address = _proxmox.Address, Pin = _proxmox.Fingerprint, Fields = vault.Protect(ProxmoxFields), Enabled = true, ChangesEnabled = true },
            new() { Name = "wifi", Kind = SourceKind.UniFi, Address = _unifi.Address, Pin = _unifi.Fingerprint, Fields = vault.Protect(new() { ["key"] = FakeUniFi.Key }), Enabled = true, ChangesEnabled = true },
        ];
        await QueryAsync(db => { db.Sources.AddRange(sources); return db.SaveChangesAsync(Ct); });
        var runner = app.Services.GetRequiredService<CollectionRunner>();
        runner.Wake();
        for (var i = 0; i < 200 && await QueryAsync(db => db.Runs.CountAsync(Ct)) < 2; i++)
            await Task.Delay(50, Ct);
        Assert.All(_proxmox.Requests, r => Assert.StartsWith("GET ", r));

        var devices = await QueryAsync(db => db.Devices.AsNoTracking().Include(d => d.Interfaces).ToListAsync(Ct));
        Device Named(string name) => devices.Single(d => d.Name == name);
        var (web, dns, ap, sw, host) = (Named("web"), Named("dns"), Named("ap-hall"), Named("sw-attic"), Named("pve1"));
        var port = sw.Interfaces.Single(i => i.Name == "Port 1");
        var admin = await app.SignedInAsync(Role.Admin);
        await TwoFactorTests.TurnOnAsync(admin);

        async Task<string> TextAsync(string url, Dictionary<string, string> form, string handler = "") => await (await admin.SubmitAsync(url, form, handler)).TextAsync();
        async Task<Change> ConfirmAsync(HttpResponseMessage proposed)
        {
            Assert.True(proposed.StatusCode == HttpStatusCode.Redirect, await proposed.TextAsync());
            var url = proposed.Headers.Location!.ToString();
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(url, Ct)).StatusCode);
            await admin.SubmitAsync(url, new() { ["password"] = NexusApp.Password }, "?handler=Confirm");
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(url, Ct)).StatusCode);
            var id = Guid.Parse(url.Split('/')[^1]);
            return await QueryAsync(db => db.Changes.AsNoTracking().SingleAsync(c => c.Id == id, Ct));
        }

        // As long as nobody knows where Nexus is, nothing is turned off.
        var (machine, restart, power) = ($"/devices/{web.Id}/machine", $"/devices/{ap.Id}/restart", $"/devices/{sw.Id}/ports/{port.Id}/change");
        var off = new Dictionary<string, string> { ["running"] = "false" };
        Assert.Contains("not known where Nexus runs", await TextAsync(machine, off, "?handler=Power"));
        Assert.Contains("not known where Nexus runs", await TextAsync(restart, []));
        Assert.Contains("not known where Nexus runs", await admin.GetStringAsync(power, Ct));
        Assert.Equal(ChangeOutcome.Applied, (await ConfirmAsync(await admin.SubmitAsync(machine, new() { ["tags"] = "x y" }, "?handler=Tags"))).Outcome);
        Assert.Equal("x;y", _web.Tags);

        // Nexus is the container; its host hangs off port 10 of the switch, and the access point off port 1.
        await QueryAsync(db =>
        {
            db.Protections.Add(new() { DeviceId = dns.Id, IsNexus = true });
            db.Links.AddRange(new Link { DeviceId = host.Id, UplinkId = sw.Id, UplinkInterfaceId = sw.Interfaces.Single(i => i.Name == "Port 10").Id }, new Link { DeviceId = ap.Id, UplinkId = sw.Id, UplinkInterfaceId = port.Id });
            return db.SaveChangesAsync(Ct);
        });
        Assert.Contains("dns is protected: Nexus runs there", await TextAsync($"/devices/{dns.Id}/machine", off, "?handler=Power"));
        Assert.Equal(ChangeOutcome.Applied, (await ConfirmAsync(await admin.SubmitAsync(machine, off, "?handler=Power"))).Outcome);
        Assert.Equal("stopped", _web.Status);
        var action = await ConfirmAsync(await admin.SubmitAsync(restart, []));
        Assert.Equal((ChangeOutcome.Applied, null), (action.Outcome, action.Undo));
        Assert.Contains("tv", action.Affected[0]);
        var cycle = await ConfirmAsync(await admin.SubmitAsync(power, [], "?handler=Power"));
        Assert.Equal(ChangeOutcome.Applied, cycle.Outcome); // only the access point needs it
        Assert.Contains("until it is back: ap-hall", string.Join("|", cycle.Affected));
        Assert.Contains(cycle.Affected, l => l.StartsWith("Without network until it is back:", StringComparison.Ordinal) && l.Contains("tv"));
        Assert.Equal(2, _unifi.Done.Count);

        // Once something that Nexus needs hangs behind the access point, neither is possible.
        await QueryAsync(async db =>
        {
            var behind = new Device();
            (behind.Entered.Name, behind.Entered.Kind) = ("desk", DeviceKind.Computer);
            db.Devices.Add(behind);
            db.Links.Add(new() { DeviceId = behind.Id, UplinkId = ap.Id });
            db.Protections.Add(new() { DeviceId = behind.Id });
            return await db.SaveChangesAsync(Ct);
        });
        Assert.Contains("on the way from desk to", await TextAsync(restart, []));
        Assert.Contains("This port is protected", await admin.GetStringAsync(power, Ct));
        Assert.Contains("is protected", await TextAsync(power, [], "?handler=Power"));

        // The guided list: the switch learns the VLAN from Nexus, the rest is done by hand.
        await QueryAsync(async db =>
        {
            var firewall = new Device();
            (firewall.Entered.Name, firewall.Entered.Kind) = ("fw", DeviceKind.Router);
            db.Devices.Add(firewall);
            db.Links.Add(new() { DeviceId = sw.Id, UplinkId = firewall.Id });
            return await db.SaveChangesAsync(Ct);
        });
        Assert.Contains("Enter a number", await admin.GetStringAsync("/networks/vlan?name=lab", Ct));
        var list = $"/networks/vlan?vlan=40&name=lab&port={port.Id}";
        var steps = await admin.GetStringAsync(list, Ct);
        Assert.Contains("0 of 4 done", steps);
        Assert.Contains("fw: the VLAN, with an address range", steps);
        Assert.Contains("the port on the way", steps);
        await ConfirmAsync(await admin.SubmitAsync(list, new() { ["device"] = sw.Id.ToString() }));
        Assert.Equal((40, "lab"), _unifi.Added.Values.Single());
        for (var i = 0; i < 200 && !steps.Contains("1 of 4 done"); i++, await Task.Delay(50, Ct))
            steps = await admin.GetStringAsync(list, Ct);
        Assert.Contains("knows VLAN 40, as lab", steps);

        foreach (var role in (Role[])[Role.Viewer, Role.Operator])
            foreach (var page in (string[])[machine, restart, power, list])
                Assert.Equal("/access-denied", (await (await app.SignedInAsync(role)).GetAsync(page, Ct)).Headers.Location?.AbsolutePath);
    }
}
