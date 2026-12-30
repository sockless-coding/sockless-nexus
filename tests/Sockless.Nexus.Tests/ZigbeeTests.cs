using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Features.Alerts;
using Sockless.Nexus.Features.Zigbee;
using Sockless.Nexus.Integrations.Slzb;
using Sockless.Nexus.Integrations.Zigbee2Mqtt;

namespace Sockless.Nexus.Tests;

public sealed class ZigbeeTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly FakeZigbee2Mqtt _zigbee = new();
    private readonly FakeSlzb _box = new();
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _zigbee.StartAsync();
        await _box.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _zigbee.DisposeAsync();
        await _box.DisposeAsync();
    }

    private Task<Snapshot> ReadZigbeeAsync(string token = FakeZigbee2Mqtt.Token, bool allowed = true, double seconds = 20) =>
        new Zigbee2MqttCollector(TimeSpan.FromSeconds(seconds)).CollectAsync(new(_zigbee.Address, new Dictionary<string, string> { ["token"] = token, ["clear"] = allowed ? "true" : "" }, null), Ct);

    private Task<Snapshot> ReadBoxAsync(string password = FakeSlzb.Password, bool allowed = true) =>
        new SlzbCollector().CollectAsync(new(_box.Address, new Dictionary<string, string> { ["user"] = FakeSlzb.User, ["password"] = password, ["clear"] = allowed ? "true" : "" }, null), Ct);

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private async Task<Source> AddAsync(string name, SourceKind kind)
    {
        await _app.ReadyAsync();
        var source = new Source { Name = name, Kind = kind, Address = "http://192.0.2.1:80/", Enabled = true, NextRunAt = DateTimeOffset.UtcNow.AddDays(1) };
        await QueryAsync(db => { db.Sources.Add(source); return db.SaveChangesAsync(Ct); });
        return source;
    }

    private async Task SaveAsync(Source source, Snapshot snapshot)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        await CollectionRunner.SaveAsync(db, scope.ServiceProvider.GetRequiredService<Reconciler>(), await db.Sources.SingleAsync(s => s.Id == source.Id, Ct), snapshot, null, DateTimeOffset.UtcNow, Ct);
    }

    [Fact]
    public async Task Reads_the_devices_and_how_they_are_doing()
    {
        var snapshot = await ReadZigbeeAsync();
        Assert.True(snapshot.IsComplete);
        Assert.Empty(snapshot.Notes);
        Assert.Equal(5, snapshot.Devices.Count);
        var hub = snapshot.Devices[0];
        Assert.Equal((FakeZigbee2Mqtt.Hub, new ZigbeeNetworkFact("2.14.4", 15, "6754") { Coordinator = "EmberZNet" }), (hub.Key, hub.ZigbeeNetwork));

        var motion = snapshot.Devices.Single(d => d.Name == "hall/motion");
        Assert.Equal(("0x00124b0000000010", "Example", "MS-1", "1.0.2", hub.Key), (motion.Key, motion.Manufacturer, motion.Model, motion.Software, motion.UplinkKey));
        Assert.Equal(new ZigbeeFact(motion.Key, ZigbeeRole.EndDevice) { What = "Motion sensor", Description = "Behind the coats", Signal = 120, Battery = 100, IsOnline = true, LastHeardAt = new(2026, 12, 30, 9, 0, 0, TimeSpan.Zero) }, motion.Zigbee);

        var lamp = snapshot.Devices.Single(d => d.Name == "kitchen lamp").Zigbee!;
        Assert.Equal((ZigbeeRole.Router, true, null, DateTimeOffset.FromUnixTimeMilliseconds(1798624800000)), (lamp.Role, lamp.HasUpdate, lamp.Battery, lamp.LastHeardAt));
        Assert.True(snapshot.Devices.Single(d => d.Name == "cellar door").Zigbee is { IsOffline: true } door && door.NeedsBattery());

        // One that Zigbee2MQTT doesn't know the model of.
        var unknown = snapshot.Devices.Single(d => d.Key == "0x00124b0000000013");
        Assert.Equal(("raw-maker", "raw-model", true, false), (unknown.Manufacturer, unknown.Model, unknown.Zigbee!.IsIncomplete, unknown.Zigbee.IsBatteryLow));
    }

    [Fact]
    public async Task Only_listens_and_keeps_nothing_of_what_devices_measure()
    {
        var snapshot = await ReadZigbeeAsync();
        await Task.Delay(100, Ct);
        Assert.Empty(_zigbee.Received);
        Assert.Equal(["GET /api"], _zigbee.Requests);
        var stored = System.Text.Json.JsonSerializer.Serialize(snapshot.Devices, NetworkJson.Options);
        Assert.DoesNotContain("occupancy", stored);
        Assert.DoesNotContain("contact", stored);
    }

    [Fact]
    public async Task Secrets_are_only_sent_without_encryption_when_that_is_allowed()
    {
        Assert.Contains("no encryption", (await Assert.ThrowsAsync<SourceException>(() => ReadZigbeeAsync(allowed: false))).Message);
        Assert.Contains("no encryption", (await Assert.ThrowsAsync<SourceException>(() => ReadBoxAsync(allowed: false))).Message);
        Assert.Empty(_zigbee.Requests);
        Assert.Empty(_box.Requests);
    }

    [Fact]
    public async Task Says_what_is_wrong_with_Zigbee2MQTT()
    {
        var refused = await Assert.ThrowsAsync<SourceException>(() => ReadZigbeeAsync("wrong-token"));
        Assert.Contains("refused the token", refused.Message);
        Assert.DoesNotContain("wrong-token", refused.ToString());

        _zigbee.HasAvailability = false;
        var snapshot = await ReadZigbeeAsync();
        Assert.True(snapshot.IsComplete);
        Assert.Contains("Availability is off", Assert.Single(snapshot.Notes));
        Assert.All(snapshot.Devices, d => Assert.Null(d.Zigbee?.IsOnline));

        // Without what it says about one of them, the run is partial.
        _zigbee.Silent.Add("kitchen lamp");
        snapshot = await ReadZigbeeAsync(seconds: 1);
        Assert.Contains("1 of its devices", Assert.Single(snapshot.Problems));
        Assert.Equal(5, snapshot.Devices.Count);

        _zigbee.State = "offline";
        Assert.Contains("starting or stopping", (await Assert.ThrowsAsync<SourceException>(() => ReadZigbeeAsync())).Message);
        await _zigbee.DisposeAsync();
        Assert.Contains("can't be reached", (await Assert.ThrowsAsync<SourceException>(() => ReadZigbeeAsync())).Message);
    }

    [Fact]
    public async Task Reads_the_radios_of_a_coordinator()
    {
        var snapshot = await ReadBoxAsync();
        Assert.True(snapshot.IsComplete);
        var box = Assert.Single(snapshot.Devices);
        Assert.Equal(("device/00:00:5e:00:53:60", "zigbee-hub", "SMLIGHT", "SLZB-EXAMPLE", "SLZB-OS 3.2.6"), (box.Key, box.Name, box.Manufacturer, box.Model, box.Software));
        Assert.Equal("Ethernet 192.0.2.60", $"{box.Interfaces.Single().Name} {box.Interfaces.Single().Addresses.Single().Ip}");
        Assert.Equal(["CHIP-A ZigbeeCoordinator 20250101 36 True", "CHIP-B Thread 20250202 34 False"], box.Radios.Select(r => $"{r.Name} {r.Role} {r.Firmware} {r.Temperature} {r.IsUsed}"));
        Assert.Equal(39, box.Hardware!.ProcessorTemperature);
        Assert.Equal(["GET /ha_info", "GET /ha_sensors"], _box.Requests);

        _box.HasSensors = false;
        snapshot = await ReadBoxAsync();
        Assert.False(snapshot.IsComplete);
        Assert.Equal(2, Assert.Single(snapshot.Devices).Radios.Count);

        Assert.Contains("refused the user or password", (await Assert.ThrowsAsync<SourceException>(() => ReadBoxAsync("wrong"))).Message);
        _box.IsOld = true;
        Assert.Contains("update its software", (await Assert.ThrowsAsync<SourceException>(() => ReadBoxAsync())).Message);
    }

    [Theory]
    [InlineData("zigbee.example.com", "http://zigbee.example.com:8080/")]
    [InlineData("http://192.0.2.7:8099/#/devices", "http://192.0.2.7:8099/")]
    [InlineData("https://home.example.com/z2m/", "https://home.example.com:443/z2m/")]
    [InlineData("http://[2001:db8::7]", "http://[2001:db8::7]:8080/")]
    [InlineData("http://me:secret@192.0.2.7", null)]
    [InlineData("mqtt://192.0.2.7", null)]
    public void Addresses(string text, string? expected) => Assert.Equal(expected, new Zigbee2MqttCollector().ParseAddress(text));

    [Fact]
    public async Task Devices_hang_from_their_coordinator_and_have_a_page_of_their_own()
    {
        var (zigbee, slzb) = (await AddAsync("Home network", SourceKind.Zigbee2Mqtt), await AddAsync("Box", SourceKind.Slzb));
        _zigbee.IsOpen = true;
        await SaveAsync(zigbee, await ReadZigbeeAsync());
        await SaveAsync(slzb, await ReadBoxAsync());

        var viewer = await _app.SignedInAsync(Role.Viewer);
        async Task<string> GetAsync(string url) => WebUtility.HtmlDecode(await viewer.GetStringAsync(url, Ct));
        var html = await GetAsync("/zigbee");
        Assert.Contains("Zigbee devices: 4", html);
        Assert.Contains("Motion sensor", html);
        Assert.Contains("Battery nearly empty", html);
        Assert.True(html.IndexOf("cellar door", StringComparison.Ordinal) < html.IndexOf("hall/motion", StringComparison.Ordinal)); // needs attention
        Assert.DoesNotContain("Can join now", html); // one view at a time
        html = await GetAsync("/zigbee?only=Offline");
        Assert.Contains("cellar door", html);
        Assert.DoesNotContain("hall/motion", html);
        Assert.Contains("kitchen lamp", await GetAsync("/zigbee?q=0x00124b0000000011"));
        Assert.Contains("Can join now", await GetAsync("/zigbee?view=networks"));
        html = await GetAsync("/zigbee?view=radios");
        Assert.Contains("<td>Thread</td>", html);
        Assert.Contains("Nothing connected", html);

        // Not between everything else, unless somebody asks for them.
        html = await GetAsync("/devices");
        Assert.DoesNotContain("kitchen lamp", html);
        Assert.Contains("4 smart home devices", html);
        Assert.Contains("kitchen lamp", await GetAsync("/devices?kind=Light"));
        html = await GetAsync("/smart-home?connection=Zigbee");
        Assert.Contains("kitchen lamp", html);
        Assert.Contains("Offline", html);
        Assert.Contains("kitchen lamp", await GetAsync("/devices?q=lamp"));

        var devices = await QueryAsync(db => db.Devices.AsNoTracking().ToListAsync(Ct));
        var (lamp, hub, box) = (devices.Single(d => d.Name == "kitchen lamp"), devices.Single(d => d.Name == "Zigbee coordinator"), devices.Single(d => d.Name == "zigbee-hub"));
        html = await GetAsync($"/devices/{lamp.Id}");
        Assert.Contains("0x00124b0000000011", html);
        Assert.Contains($"/devices/{hub.Id}\">Zigbee coordinator</a>, wireless", html);
        Assert.Contains("hall/motion", await GetAsync($"/devices/{hub.Id}/outage"));

        // A person says that the coordinator is a radio in the box. The next run keeps that.
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            Assert.NotNull(await scope.ServiceProvider.GetRequiredService<Reconciler>().MergeAsync(box.Id, hub.Id, Ct));
            await db.SaveChangesAsync(Ct);
        }
        await SaveAsync(zigbee, await ReadZigbeeAsync());
        Assert.Equal(5, await QueryAsync(db => db.Devices.CountAsync(Ct)));
        html = await GetAsync($"/devices/{box.Id}");
        Assert.Contains("<h1>zigbee-hub</h1>", html);
        Assert.Contains("Zigbee network", html);
        Assert.Contains("CHIP-B", html);
        Assert.Contains("hall/motion", await GetAsync($"/devices/{box.Id}/outage"));

        // Nexus doesn't sign in to Zigbee devices. If it seemed so, each would be a gap in what is known about protected paths.
        await using var last = _app.Services.CreateAsyncScope();
        var reader = last.ServiceProvider.GetRequiredService<TopologyReader>();
        var read = await reader.ReadAsync(Ct);
        Assert.Equal(box.Id, Assert.Single(read.Topology.Of(lamp.Id)).Uplink.DeviceId);
        var paths = await reader.ProtectAsync(read, Ct);
        Assert.Contains(box.Id, paths.Devices.Keys);
        Assert.DoesNotContain(lamp.Id, paths.Devices.Keys);
        Assert.DoesNotContain(paths.Gaps, g => g.Contains("lamp"));
    }

    [Fact]
    public async Task Questions_the_network_only_when_a_person_asks()
    {
        await _app.ReadyAsync();
        var source = new Source { Name = "Home network", Kind = SourceKind.Zigbee2Mqtt, Address = _zigbee.Address, Enabled = true, NextRunAt = DateTimeOffset.UtcNow.AddDays(1) };
        source.Fields = _app.Services.GetRequiredService<SecretVault>().Protect(new Dictionary<string, string> { ["token"] = FakeZigbee2Mqtt.Token, ["clear"] = "true" });
        await QueryAsync(db => { db.Sources.Add(source); return db.SaveChangesAsync(Ct); });
        await SaveAsync(source, await ReadZigbeeAsync());
        Assert.Empty(_zigbee.Received);

        const string Page = "/zigbee?view=mesh";
        var (viewer, person) = (await _app.SignedInAsync(Role.Viewer), await _app.SignedInAsync(Role.Operator));
        async Task<string> GetAsync(string url) => WebUtility.HtmlDecode(await viewer.GetStringAsync(url, Ct));
        Task<HttpResponseMessage> AskAsync(HttpClient browser, Guid id) => browser.SubmitAsync(Page, new() { ["source"] = id.ToString() }, "&handler=Ask");
        async Task<string> AnsweredAsync()
        {
            for (var i = 0; i < 100; i++, await Task.Delay(50, Ct))
                if (await GetAsync(Page) is var page && !page.Contains("data-live"))
                    return page;
            throw new TimeoutException();
        }

        var html = await GetAsync(Page);
        Assert.Contains("Not known yet", html);
        Assert.DoesNotContain("Question the network", html);
        // A viewer has no form there, but does have a token on every page.
        Assert.Equal("/access-denied", (await AskAsync(viewer, source.Id)).Headers.Location?.AbsolutePath);
        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(person, Guid.NewGuid())).StatusCode);
        Assert.Empty(_zigbee.Received);

        var answer = new TaskCompletionSource();
        _zigbee.Asked = answer.Task;
        Assert.Contains("Question the network", await person.GetStringAsync(Page, Ct));
        Assert.Equal(HttpStatusCode.Redirect, (await AskAsync(person, source.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await AskAsync(person, source.Id)).StatusCode); // is running already
        Assert.Contains("data-live", await GetAsync(Page));
        answer.SetResult();
        html = await AnsweredAsync();
        var sent = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(Assert.Single(_zigbee.Received));
        Assert.Equal(("bridge/request/networkmap", "raw"), (sent.GetProperty("topic").GetString(), sent.GetProperty("payload").GetProperty("type").GetString()));
        Assert.Equal(1, await QueryAsync(db => db.Audit.CountAsync(a => a.Action == "zigbee.questioned", Ct)));

        // The one that moved goes through the lamp now, and nobody heard the door.
        Assert.Contains("Didn't answer", html);
        Assert.Contains("No router named these.", html);
        var mesh = await QueryAsync(db => db.ZigbeeMeshes.AsNoTracking().SingleAsync(Ct));
        Assert.Equal(("0x00124b0000000011", FakeZigbee2Mqtt.Hub, null, null), (mesh.Facts.WayOf("0x00124b0000000010")?.Router, mesh.Facts.WayOf("0x00124b0000000013")?.Router, mesh.Facts.WayOf("0x00124b0000000012"), mesh.Facts.WayOf("0x00124b0000000011")));
        var motion = await QueryAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.Discovered.Name == "hall/motion", Ct));
        Assert.Contains("Goes through</dt><dd><a href=\"/devices/", await GetAsync($"/devices/{motion.Id}"));

        // The normal collection keeps it, and so does a try that fails.
        await SaveAsync(source, await ReadZigbeeAsync());
        _zigbee.Map = null;
        await AskAsync(person, source.Id);
        html = await AnsweredAsync();
        Assert.Contains("couldn't question the network", html);
        Assert.Contains("Didn't answer", html);
        Assert.Equal(mesh.ReadAt, await QueryAsync(db => db.ZigbeeMeshes.Select(m => m.ReadAt).SingleAsync(Ct)));
    }

    [Fact]
    public async Task Can_be_stopped_after_it_was_disposed()
    {
        // A host that is disposed while it stops does it in that order, now and then.
        await _app.ReadyAsync();
        var reader = _app.Services.GetRequiredService<MeshReader>();
        reader.Dispose();
        await reader.StopAsync(Ct);
    }

    [Fact]
    public async Task Gives_alerts_that_end_when_it_is_solved()
    {
        var source = await AddAsync("Home network", SourceKind.Zigbee2Mqtt);
        async Task<List<string>> CheckAsync(DateTimeOffset at)
        {
            await SaveAsync(source, await ReadZigbeeAsync());
            await _app.Services.GetRequiredService<WatchForProblems>().CheckAsync(at, Ct);
            return await QueryAsync(db => db.Alerts.Where(a => a.OpenedAt != null).OrderBy(a => a.Title).Select(a => a.Title).ToListAsync(Ct));
        }
        void Door(int battery, bool isOnline)
        {
            var door = _zigbee.Devices["cellar door"];
            door.State["battery"] = battery;
            _zigbee.Devices["cellar door"] = door with { IsOnline = isOnline };
        }

        var now = DateTimeOffset.UtcNow;
        const string Battery = "The battery of cellar door is nearly empty", Offline = "cellar door is offline";
        Assert.Equal([Battery], await CheckAsync(now)); // being offline has to last
        Assert.Equal([Offline, Battery], (await CheckAsync(now + FindProblems.ZigbeePatience)).OrderBy(t => t == Battery));
        Door(battery: 13, isOnline: true);
        Assert.Equal([Battery], await CheckAsync(now.AddHours(2))); // a bit warmer, not a new battery
        Door(battery: 100, isOnline: true);
        Assert.Empty(await CheckAsync(now.AddHours(4)));
        Assert.Equal(2, await QueryAsync(db => db.Events.CountAsync(e => e.Kind == EventKind.Solved, Ct)));
    }

    [Fact]
    public async Task An_empty_token_keeps_the_stored_one_when_editing()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        await admin.SubmitAsync("/sources/new/Zigbee2Mqtt", new() { ["Input.Name"] = "Zigbee", ["Input.Address"] = "192.0.2.7", ["Input.Fields[token]"] = "a-secret", ["Input.Fields[clear]"] = "true", ["Input.IntervalMinutes"] = "15" });
        var source = await QueryAsync(db => db.Sources.AsNoTracking().SingleAsync(Ct));
        await admin.SubmitAsync($"/sources/{source.Id}/edit", new() { ["Input.Name"] = "Other name", ["Input.Address"] = source.Address, ["Input.Fields[token]"] = "", ["Input.Fields[clear]"] = "true", ["Input.IntervalMinutes"] = "15" });
        var after = await QueryAsync(db => db.Sources.AsNoTracking().SingleAsync(Ct));
        Assert.Equal("Other name", after.Name);
        Assert.Equal("a-secret", _app.Services.GetRequiredService<SecretVault>().Reveal(after.Fields)["token"]);

        // Never sent to another address than the one it was entered for.
        await admin.SubmitAsync($"/sources/{source.Id}/edit", new() { ["Input.Name"] = "Other name", ["Input.Address"] = "192.0.2.8", ["Input.Fields[token]"] = "", ["Input.Fields[clear]"] = "true", ["Input.IntervalMinutes"] = "15" });
        after = await QueryAsync(db => db.Sources.AsNoTracking().SingleAsync(Ct));
        Assert.False(_app.Services.GetRequiredService<SecretVault>().Reveal(after.Fields).ContainsKey("token"));
    }
}
