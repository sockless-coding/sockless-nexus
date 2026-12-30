using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Features.Alerts;
using Sockless.Nexus.Integrations.HomeAssistant;

namespace Sockless.Nexus.Tests;

public sealed class HomeAssistantTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly FakeHomeAssistant _home = new();
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _home.StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _home.DisposeAsync();
    }

    private Task<Snapshot> CollectAsync(string token = FakeHomeAssistant.Token, string? pin = null) =>
        new HomeAssistantCollector().CollectAsync(new(_home.Address, new Dictionary<string, string> { ["token"] = token }, pin ?? _home.Fingerprint), Ct);

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    [Fact]
    public async Task Reads_its_updates_problems_and_last_backup()
    {
        var snapshot = await CollectAsync();
        Assert.Empty(snapshot.Problems);
        var device = Assert.Single(snapshot.Devices, d => d.HomeAssistant is not null);
        Assert.Equal(("server", "Home", "Home Assistant OS 17.0"), (device.Key, device.Name, device.Software));
        var facts = device.HomeAssistant!;
        Assert.Equal(["Example app 1.0 1.0 False False", "Home Assistant Core 2026.12.3 2026.12.4 True False", "Home Assistant Operating System 17.0 17.0 False False", "Home Assistant Supervisor 2026.12.0 2026.12.1 True True"],
            facts.Updates.Select(u => $"{u.Name} {u.Installed} {u.Latest} {u.IsWaiting} {u.IsAutomatic}"));
        Assert.Equal(["App Example app failed to start at boot: Failed", "Automatic backup could not be created: Warning"], facts.Issues.Select(i => $"{i.Title}: {i.Severity.Health}"));
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 3, 45, 0, TimeSpan.Zero), facts.LastBackupAt);
    }

    [Fact]
    public async Task Only_reads_and_keeps_nothing_of_what_it_controls()
    {
        var kept = System.Text.Json.JsonSerializer.Serialize(await CollectAsync(), NetworkJson.Options);
        Assert.All(_home.Requests, r => Assert.StartsWith("GET ", r));
        Assert.DoesNotContain(_home.Requests, r => r.Contains("person") || r.Contains("kitchen") || r.Contains("bulb") || r.EndsWith("/api/states", StringComparison.Ordinal));
        Assert.Equal(["config/entity_registry/list_for_display", "repairs/list_issues", "frontend/get_translations", "config/device_registry/list", .. Enumerable.Repeat("matter/node_diagnostics", 4)], _home.Commands);
        Assert.DoesNotContain("camera", kept);
        Assert.DoesNotContain("Desk bulb", kept);
    }

    [Fact]
    public async Task Lists_the_devices_that_use_Thread_and_asks_each_only_once()
    {
        var time = new Clock();
        var collector = new HomeAssistantCollector(time);
        Task<Snapshot> ReadAsync() => collector.CollectAsync(new(_home.Address, new Dictionary<string, string> { ["token"] = FakeHomeAssistant.Token }, _home.Fingerprint), Ct);
        static string Say(DeviceFact d) => $"{d.Name}: {d.Thread!.Network} {d.Thread.Sleeps} {d.Thread.IsOnline}";

        var snapshot = await ReadAsync();
        Assert.Empty(snapshot.Problems);
        Assert.Equal(["Cellar hatch: example-thread True True", "Heater plug: example-thread False False"], snapshot.Devices.Where(d => d.Thread is not null).Select(Say).Order());
        Assert.Equal(["bridge", "bulb", "door", "plug"], _home.Asked.Order()); // not the one behind the bridge

        // Going offline needs no question to the device.
        _home.Asked.Clear();
        _home.Matter["door"] = _home.Matter["door"] with { State = "unavailable" };
        Assert.Contains("Cellar hatch: example-thread True False", (await ReadAsync()).Devices.Where(d => d.Thread is not null).Select(Say));
        Assert.Empty(_home.Asked);

        // One that doesn't say makes the run partial, so nothing goes missing. It is asked again later, and not every time.
        _home.Matter["new"] = ("New one", null, null, "unknown", "on");
        for (var i = 0; i < 2; i++)
            Assert.Contains("New one", Assert.Single((await ReadAsync()).Problems));
        Assert.Equal(["new"], _home.Asked);
        _home.Matter["new"] = ("New one", null, "thread", "end_device", "on");
        time.Now += TimeSpan.FromHours(1);
        snapshot = await ReadAsync();
        Assert.Empty(snapshot.Problems);
        Assert.Equal(3, snapshot.Devices.Count(d => d.Thread is not null));
        Assert.Equal(["new", "new"], _home.Asked);
    }

    [Fact]
    public async Task Shows_Thread_devices_and_gives_an_alert_when_one_is_offline()
    {
        await _app.ReadyAsync();
        var source = new Source { Name = "Home", Kind = SourceKind.HomeAssistant, Address = "https://192.0.2.1/", Enabled = true, NextRunAt = DateTimeOffset.UtcNow.AddDays(1) };
        await QueryAsync(db => { db.Sources.Add(source); return db.SaveChangesAsync(Ct); });
        async Task ReadAsync()
        {
            var snapshot = await CollectAsync();
            await using var scope = _app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            await CollectionRunner.SaveAsync(db, scope.ServiceProvider.GetRequiredService<Reconciler>(), await db.Sources.SingleAsync(s => s.Id == source.Id, Ct), snapshot, null, DateTimeOffset.UtcNow, Ct);
        }
        await ReadAsync();

        var viewer = await _app.SignedInAsync(Role.Viewer);
        var html = WebUtility.HtmlDecode(await viewer.GetStringAsync("/zigbee", Ct)); // there is no Zigbee here, so it starts with Thread
        Assert.Contains("Thread devices: 2", html);
        Assert.Contains("Heater plug", html);
        Assert.DoesNotContain("Desk bulb", html);
        var plug = await QueryAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.Discovered.Name == "Heater plug", Ct));
        Assert.Equal(DeviceKind.SmartPlug, plug.Kind);
        Assert.Contains("example-thread", await viewer.GetStringAsync($"/devices/{plug.Id}", Ct));

        // Nexus doesn't sign in to them. If it seemed so, each would be a gap in the protected paths and block changes.
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var topology = scope.ServiceProvider.GetRequiredService<TopologyReader>();
            var paths = await topology.ProtectAsync(await topology.ReadAsync(Ct), Ct);
            Assert.DoesNotContain(paths.Gaps, g => g.Contains("Heater plug") || g.Contains("Cellar hatch"));
        }

        var now = DateTimeOffset.UtcNow;
        async Task<List<string>> CheckAsync(DateTimeOffset at)
        {
            await _app.Services.GetRequiredService<WatchForProblems>().CheckAsync(at, Ct);
            return await QueryAsync(db => db.Alerts.Where(a => a.Kind == AlertKind.ZigbeeOffline && a.OpenedAt != null).Select(a => a.Title).ToListAsync(Ct));
        }
        Assert.Empty(await CheckAsync(now)); // it has to last
        Assert.Equal(["Heater plug is offline"], await CheckAsync(now + FindProblems.ZigbeePatience));
        _home.Matter["plug"] = _home.Matter["plug"] with { State = "off" };
        await ReadAsync();
        Assert.Empty(await CheckAsync(now.AddHours(2)));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Says_what_is_wrong()
    {
        await Assert.ThrowsAsync<UntrustedSourceException>(() => CollectAsync(pin: new string('A', 64)));
        Assert.Empty(_home.Requests);
        Assert.Contains("refused", (await Assert.ThrowsAsync<HttpStatusException>(() => CollectAsync("wrong"))).Message);

        _home.Entities["update.example_app_update"] = ("hassio", "update", "unavailable", new { friendly_name = "Example app" });
        Assert.Contains("Example app", Assert.Single((await CollectAsync()).Problems));

        _home.State = "STARTING";
        Assert.Contains("starting", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync())).Message);
    }

    [Theory]
    [InlineData("home.example.com", "https://home.example.com:443/")]
    [InlineData("https://home.example.com:8123/lovelace", "https://home.example.com:8123/")]
    [InlineData("http://home.example.com:8123", null)]
    public void Addresses(string text, string? expected) => Assert.Equal(expected, new HomeAssistantCollector().ParseAddress(text));

    [Fact]
    public async Task Gives_alerts_that_end_when_it_is_solved()
    {
        _home.Matter.Clear();
        await _app.ReadyAsync();
        var source = new Source { Name = "Home", Kind = SourceKind.HomeAssistant, Address = "https://192.0.2.1/", Enabled = true, NextRunAt = DateTimeOffset.UtcNow.AddDays(1) };
        await QueryAsync(db => { db.Sources.Add(source); return db.SaveChangesAsync(Ct); });
        async Task ReadAsync(DateTimeOffset at)
        {
            var snapshot = await CollectAsync();
            await using (var scope = _app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
                await CollectionRunner.SaveAsync(db, scope.ServiceProvider.GetRequiredService<Reconciler>(), await db.Sources.SingleAsync(s => s.Id == source.Id, Ct), snapshot, null, DateTimeOffset.UtcNow, Ct);
            }
            await _app.Services.GetRequiredService<WatchForProblems>().CheckAsync(at, Ct);
        }
        Task<List<string>> AlertsAsync() => QueryAsync(db => db.Alerts.Where(a => a.OpenedAt != null).OrderBy(a => a.Title).Select(a => a.Title + ". " + a.Message).ToListAsync(Ct));

        var now = DateTimeOffset.UtcNow;
        await ReadAsync(now);
        var alerts = await AlertsAsync();
        Assert.Equal(3, alerts.Count);
        Assert.Contains("Home Assistant on Home has updates waiting. Home Assistant Core 2026.12.4.", alerts); // the supervisor updates itself

        var viewer = await _app.SignedInAsync(Role.Viewer);
        var html = WebUtility.HtmlDecode(await viewer.GetStringAsync($"/devices/{await QueryAsync(db => db.Devices.Select(d => d.Id).SingleAsync(Ct))}", Ct));
        Assert.Contains("App Example app failed to start at boot", html);
        Assert.Contains("badge warning\">Update waiting", html);
        Assert.Contains("2026-12-30 03:45", html);

        _home.Issues.Clear();
        _home.Entities["update.home_assistant_core_update"] = ("hassio", "update", "off", FakeHomeAssistant.Update("Home Assistant Core", "2026.12.4", "2026.12.4"));
        await ReadAsync(now.AddMinutes(20));
        Assert.Empty(await AlertsAsync());
        Assert.Equal(3, await QueryAsync(db => db.Events.CountAsync(e => e.Kind == EventKind.Solved, Ct)));
    }
}
