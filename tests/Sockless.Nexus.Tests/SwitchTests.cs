using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Integrations.HomeAssistant;

namespace Sockless.Nexus.Tests;

/// <summary>Turning lights and plugs on and off through Home Assistant.</summary>
public sealed class SwitchTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly FakeHomeAssistant _home = new();
    private readonly NexusApp _app = new(postgres.NewDatabase(), new() { ["Nexus:ChangesNeedTwoFactor"] = "false" }, services =>
    {
        services.Remove(services.Single(s => s.ServiceType == typeof(IChanger) && s.ImplementationInstance is HomeAssistantChanger));
        services.AddSingleton<IChanger>(new HomeAssistantChanger(TimeSpan.FromMilliseconds(300)));
    });
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private Source _source = null!;

    public async ValueTask InitializeAsync() => await _home.StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _home.DisposeAsync();
    }

    private SourceConnection Connection => new(_home.Address, new Dictionary<string, string> { ["token"] = FakeHomeAssistant.Token }, _home.Fingerprint);

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private async Task<Device> AddAsync(string name, DeviceKind? kind, string? mac = null)
    {
        var device = new Device();
        (device.Entered.Name, device.Entered.Kind) = (name, kind);
        if (mac is not null)
            device.Interfaces.Add(new() { DeviceId = device.Id, Name = "a", Mac = MacAddress.Parse(mac) });
        await QueryAsync(db => { db.Devices.Add(device); return db.SaveChangesAsync(Ct); });
        return device;
    }

    private async Task AddSourceAsync(bool allows = true)
    {
        await _app.ReadyAsync();
        _source = new()
        {
            Name = "Home", Kind = SourceKind.HomeAssistant, Address = _home.Address, Pin = _home.Fingerprint, Enabled = true, ChangesEnabled = allows, NextRunAt = DateTimeOffset.UtcNow.AddDays(1),
            Fields = _app.Services.GetRequiredService<SecretVault>().Protect(new Dictionary<string, string> { ["token"] = FakeHomeAssistant.Token }),
        };
        await QueryAsync(db => { db.Sources.Add(_source); return db.SaveChangesAsync(Ct); });
    }

    private async Task<SwitchLink> LinkAsync(Device device, string entity, bool isImportant = false)
    {
        var link = new SwitchLink { DeviceId = device.Id, SourceId = _source.Id, Entity = entity, HomeDevice = _home.Switches[entity].Device, IsImportant = isImportant };
        await QueryAsync(db => { db.SwitchLinks.Add(link); return db.SaveChangesAsync(Ct); });
        return link;
    }

    /// <summary>Presses the button. The page with the form has the token.</summary>
    private static async Task<HttpResponseMessage> PressAsync(HttpClient browser, SwitchLink link, bool on, string back = "/smart-home")
    {
        var html = await browser.GetStringAsync("/account/password", Ct);
        var token = System.Text.RegularExpressions.Regex.Match(html, "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
        return await browser.PostAsync($"/smart-home/switch/{link.Id}?on={(on ? "true" : "false")}&back={Uri.EscapeDataString(back)}", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }), Ct);
    }

    [Fact]
    public async Task The_changer_switches_only_what_is_still_the_same()
    {
        var changer = new HomeAssistantChanger(TimeSpan.FromMilliseconds(300));
        async Task<string> RefusedAsync(ChangeRequest request) => (await Assert.ThrowsAsync<ChangeRefusedException>(() => changer.PlanAsync(Connection, request, Ct))).Message;
        var on = new SwitchPower("lamp", "light.kitchen_lamp", null, true);

        var plan = await changer.PlanAsync(Connection, on, Ct);
        Assert.Equal((new ChangedValue("Power", "Off", "On"), on with { On = false }), (Assert.Single(plan.Values), plan.Undo));
        await using (var applied = await changer.ApplyAsync(Connection, on, plan, Ct))
        {
            Assert.Null(applied.Problem);
            Assert.True((await changer.PlanAsync(Connection, on, Ct)).IsDone);
            await applied.UndoAsync(Ct);
        }
        Assert.Equal(["light.turn_on light.kitchen_lamp", "light.turn_off light.kitchen_lamp"], _home.Switched);

        Assert.Contains("no longer the same device", await RefusedAsync(on with { HomeDevice = "rack" })); // its name went to another one
        _home.Switches["light.kitchen_lamp"] = _home.Switches["light.kitchen_lamp"] with { State = "unavailable" };
        Assert.Contains("can't reach it", await RefusedAsync(on));
        foreach (var entity in (string[])["lock.front_door", "light.a/../../x", "light.a\n", "switch.", "all"])
            Assert.Contains("can't change this", await RefusedAsync(on with { Entity = entity }));
        _home.Version = "2026.11.1";
        Assert.Contains("2026.12 or newer", await RefusedAsync(on));
        Assert.Equal(2, _home.Switched.Count);
    }

    [Fact]
    public async Task Lists_what_can_be_switched_without_settings_and_network_ports()
    {
        var items = await HomeAssistantSwitches.ListAsync(Connection, Ct);
        Assert.Equal(["light.kitchen_lamp", "switch.cloud_plug", "switch.rack_plug"], items.Select(i => i.Entity).Where(e => _home.Switches.ContainsKey(e)).Order());
        Assert.Equal("0x00124b0000000011", items.Single(i => i.IsLight).Zigbee);
        Assert.Equal("00:00:5e:00:53:71", MacAddress.Format(items.Single(i => i.Entity == "switch.rack_plug").Macs.Single()));
        Assert.Empty(_home.Switched);
    }

    [Fact]
    public async Task An_Admin_chooses_what_may_be_switched()
    {
        await AddSourceAsync();
        var (plug, core) = (await AddAsync("rack plug", null, "00:00:5e:00:53:71"), await AddAsync("core", DeviceKind.Switch, "00:00:5e:00:53:11"));
        await AddAsync("Kitchen lamp", DeviceKind.Light); // the same name says nothing
        var admin = await _app.SignedInAsync(Role.Admin);
        var html = await admin.GetStringAsync("/smart-home/switching", Ct);
        Assert.Contains("Same MAC address", html);
        Assert.DoesNotContain("core_port_1", html);

        // Only those that were recognised count, whatever the browser sends.
        var fields = new Dictionary<string, string> { ["source"] = _source.Id.ToString(), ["entities"] = "light.kitchen_lamp" };
        Assert.Contains("Choose at least one", await (await admin.SubmitAsync("/smart-home/switching", fields)).TextAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync("/smart-home/switching", new(fields) { ["entities"] = "switch.rack_plug" })).StatusCode);
        var link = await QueryAsync(db => db.SwitchLinks.SingleAsync(Ct));
        Assert.Equal((plug.Id, "rack", false), (link.DeviceId, link.HomeDevice, link.IsImportant));
        Assert.Equal(DeviceKind.SmartPlug, (await QueryAsync(db => db.Devices.SingleAsync(d => d.Id == plug.Id, Ct))).Kind);

        // By hand: one that only Home Assistant knows, but never a network switch.
        var url = $"/smart-home/switching/{_source.Id}/switch.cloud_plug";
        Assert.Contains("Choose a device", await (await admin.SubmitAsync(url, new() { ["Device"] = core.Id.ToString() })).TextAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync(url, new() { ["Device"] = "new", ["IsImportant"] = "true" })).StatusCode);
        var cloud = await QueryAsync(db => db.SwitchLinks.SingleAsync(l => l.Entity == "switch.cloud_plug", Ct));
        Assert.True(cloud.IsImportant);
        Assert.Equal("Cloud plug", (await QueryAsync(db => db.Devices.SingleAsync(d => d.Id == cloud.DeviceId, Ct))).Name);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/smart-home/switching/{_source.Id}/switch.core_port_1", Ct)).StatusCode);

        await admin.SubmitAsync(url, [], "?handler=Delete");
        Assert.Equal(1, await QueryAsync(db => db.SwitchLinks.CountAsync(Ct)));
        Assert.Empty(_home.Switched);
        foreach (var role in (Role[])[Role.Viewer, Role.Operator])
            foreach (var page in (string[])["/smart-home/switching", url])
                Assert.Equal("/access-denied", (await (await _app.SignedInAsync(role)).GetAsync(page, Ct)).Headers.Location?.AbsolutePath);
    }

    [Fact]
    public async Task One_press_switches_and_is_recorded()
    {
        await AddSourceAsync();
        var lamp = await AddAsync("lamp", DeviceKind.Light);
        var link = await LinkAsync(lamp, "light.kitchen_lamp");
        var browser = await _app.SignedInAsync(Role.Operator);
        Assert.Contains($"/smart-home/switch/{link.Id}?on=true", WebUtility.HtmlDecode(await browser.GetStringAsync("/smart-home", Ct)));
        Assert.Contains($"/smart-home/switch/{link.Id}?on=true", WebUtility.HtmlDecode(await browser.GetStringAsync($"/devices/{lamp.Id}", Ct)));

        Assert.Equal("/smart-home?q=lamp", (await PressAsync(browser, link, true, "/smart-home?q=lamp")).Headers.Location?.ToString());
        Assert.Contains("lamp is on.", await browser.GetStringAsync("/smart-home", Ct));
        Assert.Equal("/smart-home", (await PressAsync(browser, link, true, "https://example.com/")).Headers.Location?.ToString()); // never to another site
        Assert.Contains("lamp is on already.", await browser.GetStringAsync("/smart-home", Ct));
        Assert.Equal(["light.turn_on light.kitchen_lamp"], _home.Switched);
        var change = await QueryAsync(db => db.Changes.SingleAsync(Ct));
        Assert.Equal((ChangeOutcome.Applied, "Turn on lamp"), (change.Outcome, change.Summary));
        Assert.Equal(["change.switched", "change.applied"], await QueryAsync(db => db.Audit.Where(a => a.Action.StartsWith("change.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct)));

        // One that doesn't do it: switched back, and it says so.
        _home.Stuck.Add("light.kitchen_lamp");
        var stuck = (await PressAsync(browser, link, false)).Headers.Location!.ToString();
        Assert.StartsWith("/changes/", stuck);
        Assert.Contains("doesn't say that it switched", WebUtility.HtmlDecode(await browser.GetStringAsync(stuck, Ct)));
        Assert.Equal("light.turn_on light.kitchen_lamp", _home.Switched.Last());

        var viewer = await _app.SignedInAsync(Role.Viewer);
        Assert.DoesNotContain("/smart-home/switch/", await viewer.GetStringAsync("/smart-home", Ct));
        Assert.Equal("/access-denied", (await PressAsync(viewer, link, true)).Headers.Location?.AbsolutePath);
        var count = _home.Switched.Count;
        await QueryAsync(db => db.Sources.ExecuteUpdateAsync(s => s.SetProperty(x => x.ChangesEnabled, false), Ct));
        Assert.Contains("Changes are not turned on", await (await PressAsync(browser, link, true)).TextAsync());
        await QueryAsync(db => db.Sources.ExecuteUpdateAsync(s => s.SetProperty(x => x.ChangesEnabled, true), Ct));
        await QueryAsync(async db => { (await db.Devices.SingleAsync(Ct)).Choose(DeviceKind.Switch, null); return await db.SaveChangesAsync(Ct); });
        Assert.Contains("belongs to the smart home", await (await PressAsync(browser, link, true)).TextAsync());
        Assert.Equal(count, _home.Switched.Count);
    }

    [Fact]
    public async Task What_something_depends_on_needs_a_preview_and_an_Admin()
    {
        await AddSourceAsync();
        var (plug, server) = (await AddAsync("rack plug", DeviceKind.SmartPlug), await AddAsync("server-1", DeviceKind.Server));
        var link = await LinkAsync(plug, "switch.rack_plug", isImportant: true);
        var (browser, admin) = (await _app.SignedInAsync(Role.Operator), await _app.SignedInAsync(Role.Admin));
        Assert.Contains("an Admin has to confirm", await (await PressAsync(browser, link, false)).TextAsync());

        // Nobody has to mark it when a cable says so.
        await QueryAsync(async db =>
        {
            await db.SwitchLinks.ExecuteUpdateAsync(l => l.SetProperty(x => x.IsImportant, false), Ct);
            db.Cables.Add(new() { Kind = CableKind.Power, FromId = server.Id, ToId = plug.Id });
            return await db.SaveChangesAsync(Ct);
        });
        Assert.Contains("an Admin has to confirm", await (await PressAsync(browser, link, false)).TextAsync());
        Assert.Contains("not known where Nexus runs", await (await PressAsync(admin, link, false)).TextAsync());

        // Nexus itself gets its power from it.
        await QueryAsync(db => { db.Protections.Add(new() { DeviceId = server.Id, IsNexus = true }); return db.SaveChangesAsync(Ct); });
        Assert.Contains("server-1 depends on it: Nexus runs there", await (await PressAsync(admin, link, false)).TextAsync());
        Assert.Empty(_home.Switched);

        // Another server does. That is shown, and asks for the password.
        var other = await AddAsync("other", DeviceKind.Server);
        await QueryAsync(db => db.Protections.ExecuteUpdateAsync(p => p.SetProperty(x => x.DeviceId, other.Id), Ct));
        var preview = (await PressAsync(admin, link, false)).Headers.Location!.ToString();
        Assert.StartsWith("/changes/", preview);
        Assert.Contains("Off: server-1", await admin.GetStringAsync(preview, Ct));
        Assert.Empty(_home.Switched);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync(preview, new() { ["password"] = NexusApp.Password }, "?handler=Confirm")).StatusCode);
        Assert.Equal(["switch.turn_off switch.rack_plug"], _home.Switched);
        Assert.Equal(ChangeOutcome.Applied, (await QueryAsync(db => db.Changes.SingleAsync(Ct))).Outcome);
    }
}
