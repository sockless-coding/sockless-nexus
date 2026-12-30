using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Integrations.Zigbee2Mqtt;

namespace Sockless.Nexus.Tests;

/// <summary>Kinds of devices, the types that people add to them, and the page for the smart home.</summary>
public sealed class SmartHomeTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private async Task<Device> AddAsync(string name, DeviceKind? discovered = null)
    {
        await _app.ReadyAsync();
        var device = new Device();
        (device.Discovered.Name, device.Discovered.Kind) = (name, discovered);
        await QueryAsync(db => { db.Devices.Add(device); return db.SaveChangesAsync(Ct); });
        return device;
    }

    private Task<Device> FindAsync(Guid id) => QueryAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.Id == id, Ct));

    private async Task<DeviceType> AddTypeAsync(HttpClient admin, string name, bool isSmartHome = true)
    {
        var response = await admin.SubmitAsync("/devices/types/new", new() { ["Input.Name"] = name, ["Input.Icon"] = "wrench", ["Input.IsSmartHome"] = isSmartHome ? "true" : "false" });
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, await response.TextAsync());
        return await QueryAsync(db => db.DeviceTypes.AsNoTracking().SingleAsync(t => t.Name == name, Ct));
    }

    [Fact]
    public async Task Zigbee_devices_are_what_they_can_do()
    {
        await using var zigbee = new FakeZigbee2Mqtt();
        void Add(string name, params object[] exposes) => zigbee.Devices[name] = (FakeZigbee2Mqtt.Device($"0x00124b00000001{zigbee.Devices.Count:00}", name, "Router", "Example", "X", name, null, exposes), [], true);
        Add("plug", FakeZigbee2Mqtt.Switched("switch", "state"), FakeZigbee2Mqtt.Measured("numeric", "power"));
        Add("double switch", FakeZigbee2Mqtt.Switched("switch", "state_l1"), FakeZigbee2Mqtt.Switched("switch", "state_l2"), FakeZigbee2Mqtt.Measured("enum", "action", "diagnostic"));
        Add("valve", new { type = "climate", features = Array.Empty<object>() }, FakeZigbee2Mqtt.Switched("lock", "child_lock"), FakeZigbee2Mqtt.Switched("switch", "window_detection"));
        Add("remote", FakeZigbee2Mqtt.Measured("enum", "action", "diagnostic"), FakeZigbee2Mqtt.Measured("numeric", "battery"));
        Add("door lock", FakeZigbee2Mqtt.Switched("lock", "state"), FakeZigbee2Mqtt.Measured("enum", "action"));
        Add("shutter", FakeZigbee2Mqtt.Switched("cover", "state"));
        Add("repeater", FakeZigbee2Mqtt.Measured("numeric", "linkquality"));
        Add("odd sensor", FakeZigbee2Mqtt.Switched("switch", "led"), FakeZigbee2Mqtt.Measured("numeric", "temperature"));
        await zigbee.StartAsync();

        var snapshot = await new Zigbee2MqttCollector(TimeSpan.FromSeconds(20)).CollectAsync(new(zigbee.Address, new Dictionary<string, string> { ["token"] = FakeZigbee2Mqtt.Token, ["clear"] = "true" }, null), Ct);
        var kinds = snapshot.Devices.ToDictionary(d => d.Name!, d => d.Kind);
        Assert.Equal(
            [DeviceKind.SmartPlug, DeviceKind.SmartPlug, DeviceKind.Thermostat, DeviceKind.RemoteControl, DeviceKind.Lock, DeviceKind.Blind, DeviceKind.SmartHome, DeviceKind.Sensor, DeviceKind.Sensor, DeviceKind.Light],
            ((string[])["plug", "double switch", "valve", "remote", "door lock", "shutter", "repeater", "odd sensor", "hall/motion", "kitchen lamp"]).Select(n => kinds[n]!.Value));
    }

    [Fact]
    public async Task Types_can_be_added_renamed_and_deleted_when_unused()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var device = await AddAsync("dusty", DeviceKind.SmartHome);
        var type = await AddTypeAsync(admin, "Robot vacuum");

        async Task<string> RefusedAsync(string name, string icon = "wrench") => await (await admin.SubmitAsync("/devices/types/new", new() { ["Input.Name"] = name, ["Input.Icon"] = icon })).TextAsync();
        Assert.Contains("already a type", await RefusedAsync("robot VACUUM"));
        Assert.Contains("already has a kind", await RefusedAsync("Access point"));
        Assert.Contains("already has a kind", await RefusedAsync("smart plug or switch"));
        Assert.Contains("Enter a name", await RefusedAsync(" "));
        Assert.Contains("Choose an icon from", await RefusedAsync("Doorbell", "nonsense"));

        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync($"/devices/{device.Id}/edit", new() { ["Input.Kind"] = type.Id.ToString() })).StatusCode);
        var saved = await FindAsync(device.Id);
        Assert.Equal(("Robot vacuum", "wrench", DeviceKind.SmartHome, null, true), (saved.KindName, saved.KindIcon, saved.Kind, saved.Entered.Kind, saved.IsTouched));
        Assert.Contains($"value=\"{type.Id}\" selected", (await admin.GetStringAsync($"/devices/{device.Id}/edit", Ct)).Replace("selected=\"selected\" value=\"" + type.Id + "\"", $"value=\"{type.Id}\" selected"));

        var url = $"/devices/types/{type.Id}";
        Assert.Contains("still in use by 1 device", await (await admin.SubmitAsync(url, [], "?handler=Delete")).TextAsync());
        await admin.SubmitAsync(url, new() { ["Input.Name"] = "Vacuum", ["Input.Icon"] = "truck", ["Input.IsSmartHome"] = "false" });
        saved = await FindAsync(device.Id);
        Assert.Equal(("Vacuum", DeviceKind.Other), (saved.KindName, saved.Kind));
        Assert.Contains("dusty", await admin.GetStringAsync("/devices", Ct)); // no longer apart

        // Without its own type, what was discovered counts again.
        await admin.SubmitAsync($"/devices/{device.Id}/edit", new() { ["Input.Kind"] = "" });
        Assert.Equal(DeviceKind.SmartHome, (await FindAsync(device.Id)).Kind);
        Assert.Equal("/devices/types", (await admin.SubmitAsync(url, [], "?handler=Delete")).Headers.Location?.ToString());
        Assert.Equal(["device-type.created", "device-type.updated", "device-type.deleted"], await QueryAsync(db => db.Audit.Where(a => a.Action.StartsWith("device-type.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct)));
        Assert.Contains("Choose a kind from the list", await (await admin.SubmitAsync($"/devices/{device.Id}/edit", new() { ["Input.Kind"] = type.Id.ToString() })).TextAsync());
    }

    [Fact]
    public async Task Several_devices_get_a_kind_at_once()
    {
        var (plug, bulb, core) = (await AddAsync("plug-1"), await AddAsync("bulb-1"), await AddAsync("core", DeviceKind.Switch));
        var browser = await _app.SignedInAsync(Role.Operator);
        var html = await browser.GetStringAsync("/smart-home?view=Unsorted", Ct);
        Assert.Contains("Devices without a kind: 2", html);
        Assert.DoesNotContain(">core<", html);

        async Task<HttpResponseMessage> SaveAsync(string to, params Guid[] devices)
        {
            var token = System.Text.RegularExpressions.Regex.Match(await browser.GetStringAsync("/account/password", Ct), "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
            return await browser.PostAsync("/smart-home?view=Unsorted", new FormUrlEncodedContent([new("__RequestVerificationToken", token), new("to", to), .. devices.Select(d => KeyValuePair.Create("devices", d.ToString()))]), Ct);
        }
        Assert.Contains("Choose what the devices are", await (await SaveAsync("", plug.Id)).TextAsync());
        Assert.Contains("at least one device", await (await SaveAsync("Light")).TextAsync());

        // A switch isn't on this page, so it can't become a plug here.
        Assert.Equal("/smart-home?view=Unsorted", (await SaveAsync("SmartPlug", plug.Id, bulb.Id, core.Id)).Headers.Location?.ToString());
        Assert.Equal([DeviceKind.SmartPlug, DeviceKind.SmartPlug, DeviceKind.Switch], [(await FindAsync(plug.Id)).Kind, (await FindAsync(bulb.Id)).Kind, (await FindAsync(core.Id)).Kind]);
        await SaveAsync("Light", bulb.Id);

        html = await browser.GetStringAsync("/smart-home?kind=Light", Ct);
        Assert.Contains("bulb-1", html);
        Assert.DoesNotContain("plug-1", html);
        Assert.Contains("Smart devices: 2", html);
        await SaveAsync("discovered", bulb.Id);
        Assert.Equal(DeviceKind.Other, (await FindAsync(bulb.Id)).Kind);
    }

    [Fact]
    public async Task Only_an_Admin_manages_types_and_a_Viewer_only_looks()
    {
        var device = await AddAsync("lamp", DeviceKind.Light);
        var type = await AddTypeAsync(await _app.SignedInAsync(Role.Admin), "Doorbell");
        foreach (var role in (Role[])[Role.Viewer, Role.Operator])
            Assert.Equal("/access-denied", (await (await _app.SignedInAsync(role)).GetAsync($"/devices/types/{type.Id}", Ct)).Headers.Location?.AbsolutePath);

        var viewer = await _app.SignedInAsync(Role.Viewer);
        var html = await viewer.GetStringAsync("/smart-home", Ct);
        Assert.Contains("lamp", html);
        Assert.DoesNotContain("Save kind", html);
        var token = System.Text.RegularExpressions.Regex.Match(await viewer.GetStringAsync("/account/password", Ct), "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
        var response = await viewer.PostAsync("/smart-home", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token, ["to"] = "Lock", ["devices"] = device.Id.ToString() }), Ct);
        Assert.Equal("/access-denied", response.Headers.Location?.AbsolutePath);
        Assert.Equal(DeviceKind.Light, (await FindAsync(device.Id)).Kind);
    }

    [Fact]
    public async Task Types_survive_a_file_and_a_merge()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var type = await AddTypeAsync(admin, "Robot vacuum");
        var token = System.Text.RegularExpressions.Regex.Match(await admin.GetStringAsync("/devices/import", Ct), "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
        using var form = new MultipartFormDataContent { { new StringContent(token), "__RequestVerificationToken" }, { new ByteArrayContent(Encoding.UTF8.GetBytes("name,kind\ndusty,robot vacuum\nplug,SmartPlug\n")), "file", "devices.csv" } };
        Assert.Equal("/devices", (await admin.PostAsync("/devices/import", form, Ct)).Headers.Location?.ToString());
        Assert.Contains("dusty,Robot vacuum", await admin.GetStringAsync("/devices/export", Ct));

        var (dusty, other) = (await QueryAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.TypeId == type.Id, Ct)), await AddAsync("seen"));
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            Assert.NotNull(await scope.ServiceProvider.GetRequiredService<Reconciler>().MergeAsync(other.Id, dusty.Id, Ct));
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal("Robot vacuum", (await FindAsync(other.Id)).KindName);
    }

    [Fact]
    public async Task Every_icon_is_there()
    {
        await _app.ReadyAsync();
        var icons = await _app.Browser().GetStringAsync("/icons.svg", Ct);
        Assert.All(DeviceType.Icons.Keys.Concat(Enum.GetValues<DeviceKind>().Select(k => k.Icon())), i => Assert.Contains($"id=\"{i}\"", icons));
    }
}
