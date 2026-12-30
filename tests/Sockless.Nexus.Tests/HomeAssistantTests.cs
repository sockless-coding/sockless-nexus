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
        var device = Assert.Single(snapshot.Devices);
        Assert.Equal(("server", "Home", "Home Assistant OS 17.0"), (device.Key, device.Name, device.Software));
        var facts = device.HomeAssistant!;
        Assert.Equal(["Example app 1.0 1.0 False False", "Home Assistant Core 2026.12.3 2026.12.4 True False", "Home Assistant Operating System 17.0 17.0 False False", "Home Assistant Supervisor 2026.12.0 2026.12.1 True True"],
            facts.Updates.Select(u => $"{u.Name} {u.Installed} {u.Latest} {u.IsWaiting} {u.IsAutomatic}"));
        Assert.Equal(["App Example app failed to start at boot: Failed", "Automatic backup could not be created: Warning"], facts.Issues.Select(i => $"{i.Title}: {i.Severity.Health}"));
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 3, 45, 0, TimeSpan.Zero), facts.LastBackupAt);
    }

    [Fact]
    public async Task Only_reads_and_asks_nothing_about_what_it_controls()
    {
        await CollectAsync();
        Assert.All(_home.Requests, r => Assert.StartsWith("GET ", r));
        Assert.DoesNotContain(_home.Requests, r => r.Contains("person") || r.Contains("kitchen") || r.EndsWith("/api/states", StringComparison.Ordinal));
        Assert.Equal(["config/entity_registry/list_for_display", "repairs/list_issues", "frontend/get_translations"], _home.Commands);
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
