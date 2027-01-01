using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Features.Alerts;
using Sockless.Nexus.Integrations.Proxmox;
using Sockless.Nexus.Integrations.ProxmoxBackup;
using Sockless.Nexus.Integrations.UniFi;
using Sockless.Nexus.Integrations.Vulnerabilities;

namespace Sockless.Nexus.Tests;

/// <summary>Updates that wait on devices without an agent, as their sources tell them.</summary>
public sealed class DeviceUpdateTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly FakeProxmox _proxmox = new();
    private readonly FakeProxmoxBackup _pbs = new();
    private readonly FakeUniFi _unifi = new();
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _proxmox.StartAsync();
        await _pbs.StartAsync();
        await _unifi.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _proxmox.DisposeAsync();
        await _pbs.DisposeAsync();
        await _unifi.DisposeAsync();
    }

    private Task<Snapshot> ReadProxmoxAsync() =>
        new ProxmoxCollector().CollectAsync(new(_proxmox.Address, new Dictionary<string, string> { ["token"] = FakeProxmox.Token, ["secret"] = FakeProxmox.Secret }, _proxmox.Fingerprint), Ct);
    private Task<Snapshot> ReadPbsAsync() =>
        new ProxmoxBackupCollector().CollectAsync(new(_pbs.Address, new Dictionary<string, string> { ["token"] = FakeProxmoxBackup.Token, ["secret"] = FakeProxmoxBackup.Secret }, _pbs.Fingerprint), Ct);
    private Task<Snapshot> ReadUniFiAsync() =>
        new UniFiCollector().CollectAsync(new(_unifi.Address, new Dictionary<string, string> { ["key"] = FakeUniFi.Key }, _unifi.Fingerprint), Ct);

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private async Task<Guid> SourceAsync(SourceKind kind, string name)
    {
        await _app.ReadyAsync();
        var source = new Source { Name = name, Kind = kind, Address = "https://192.0.2.1/", Enabled = true, NextRunAt = DateTimeOffset.UtcNow.AddDays(1) };
        await QueryAsync(db => { db.Sources.Add(source); return db.SaveChangesAsync(Ct); });
        return source.Id;
    }

    private async Task SaveAsync(Guid id, Snapshot snapshot)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        await CollectionRunner.SaveAsync(db, scope.ServiceProvider.GetRequiredService<Reconciler>(), await db.Sources.SingleAsync(s => s.Id == id, Ct), snapshot, null, DateTimeOffset.UtcNow, Ct);
    }

    /// <summary>Looks for problems, later each time.</summary>
    private async Task<List<string>> AlertsAsync(AlertKind kind = AlertKind.DeviceUpdate)
    {
        _now += TimeSpan.FromHours(1);
        await _app.Services.GetRequiredService<WatchForProblems>().CheckAsync(_now, Ct);
        return await QueryAsync(db => db.Alerts.Where(a => a.OpenedAt != null && a.Kind == kind).OrderBy(a => a.Title).Select(a => a.Title + ": " + a.Message).ToListAsync(Ct));
    }

    private Task<int> SolvedAsync() => QueryAsync(db => db.Events.CountAsync(e => e.Kind == EventKind.Solved, Ct));

    [Fact]
    public async Task Both_Proxmox_products_list_what_waits_and_are_never_asked_to_look()
    {
        _proxmox.Updates.AddRange([("pve-manager", "9.2.31", "9.3.1"), ("proxmox-kernel-new", null, "7.0.1")]);
        _pbs.Updates.Add(("proxmox-backup-server", "4.1.2-1", "4.2.0-1"));

        var node = Assert.Single((await ReadProxmoxAsync()).Devices);
        Assert.Equal((UpdateAnswer.Known, new SystemFact("proxmox", "9")), (node.Updates!.Answer, node.System));
        Assert.Equal([new("pve-manager", "9.2.31", "9.3.1"), new("proxmox-kernel-new", null, "7.0.1")], node.Updates.Waiting);
        Assert.Empty(_proxmox.Changes);

        var server = Assert.Single((await ReadPbsAsync()).Devices);
        Assert.Equal(new SystemFact("proxmox-backup", "4"), server.System);
        Assert.Equal([new("proxmox-backup-server", "4.1.2-1", "4.2.0-1")], server.Updates!.Waiting);
        Assert.All(_pbs.Requests, r => Assert.StartsWith("GET ", r));
    }

    [Fact]
    public async Task What_a_Proxmox_does_not_tell_is_unknown_and_leaves_the_rest_complete()
    {
        _proxmox.Nodes["pve2"] = "192.0.2.6";
        _proxmox.HidesUpdates = true;
        var snapshot = await ReadProxmoxAsync();
        Assert.True(snapshot.IsComplete);
        Assert.Contains("9.2.31", Assert.Single(snapshot.Notes)); // once, not for each node
        Assert.All(snapshot.Devices, d => Assert.Equal(UpdateAnswer.NotTold, d.Updates!.Answer));

        (_proxmox.HidesUpdates, _proxmox.FailsToListUpdates) = (false, true);
        _proxmox.Offline.Add("pve2");
        snapshot = await ReadProxmoxAsync();
        Assert.StartsWith("It answered 500", snapshot.Devices[0].Updates!.Reason);
        Assert.Equal("The node is offline.", snapshot.Devices[1].Updates!.Reason);
        Assert.All(snapshot.Devices, d => Assert.Equal(UpdateAnswer.Failed, d.Updates!.Answer));

        _pbs.Privileges.Remove("Sys.Audit");
        var server = Assert.Single((await ReadPbsAsync()).Devices);
        Assert.Equal(UpdateAnswer.NotTold, server.Updates!.Answer);
        Assert.Contains("Sys.Audit", server.Updates.Reason);
    }

    [Fact]
    public async Task UniFi_says_which_devices_have_newer_firmware()
    {
        var devices = (await ReadUniFiAsync()).Devices;
        Assert.Equal(["sw-attic 0", "ap-hall 1"], devices.Where(d => d.Updates is not null).Select(d => $"{d.Name} {d.Updates!.Waiting.Count}")); // no clients
        Assert.Equal(new("Firmware", "6.6.55", null), Assert.Single(devices[1].Updates!.Waiting));
    }

    [Fact]
    public async Task Waiting_updates_are_shown_and_give_an_alert_until_they_are_installed()
    {
        var (proxmox, unifi) = (await SourceAsync(SourceKind.Proxmox, "Hosts"), await SourceAsync(SourceKind.UniFi, "Network"));
        _proxmox.Updates.AddRange([("pve-manager", "9.2.31", "9.3.1"), ("zlib1g", "1.3-1", "1.3-2")]);
        await SaveAsync(proxmox, await ReadProxmoxAsync());
        await SaveAsync(unifi, await ReadUniFiAsync());
        Assert.Equal(["ap-hall has updates waiting: 1 in all. Nexus doesn't install it: update the device itself.", "pve1 has updates waiting: 2 in all. Nexus doesn't install them: update the device itself."], await AlertsAsync());

        var @operator = await _app.SignedInAsync(Role.Operator);
        var html = WebUtility.HtmlDecode(await @operator.GetStringAsync("/software/devices", Ct));
        Assert.Contains("2 updates", html);
        Assert.Contains("Firmware has an update", html);
        Assert.Contains("Nothing waiting", html);
        Assert.Contains("/software/devices", await @operator.GetStringAsync("/software", Ct)); // also without any agent
        var page = "/devices/" + await QueryAsync(db => db.Records.Where(r => r.Key == "node/pve1").Select(r => r.DeviceId).SingleAsync(Ct));
        html = await @operator.GetStringAsync(page, Ct);
        Assert.Contains("pve-manager", html);
        Assert.Contains("9.3.1", html);

        // Who may not see software sees neither the list nor the packages.
        var viewer = await _app.SignedInAsync(Role.Viewer);
        Assert.NotEqual(HttpStatusCode.OK, (await viewer.GetAsync("/software/devices", Ct)).StatusCode);
        Assert.DoesNotContain("pve-manager", await viewer.GetStringAsync(page, Ct));

        // A request that fails says nothing about the updates, so the alert stays.
        _proxmox.FailsToListUpdates = true;
        await SaveAsync(proxmox, await ReadProxmoxAsync());
        Assert.Contains("pve1 has updates waiting: 2 in all. Nexus doesn't install them: update the device itself.", await AlertsAsync());
        Assert.Contains("Unknown", await @operator.GetStringAsync("/software/devices", Ct));
        Assert.Equal(0, await SolvedAsync());

        _proxmox.FailsToListUpdates = false;
        _proxmox.Updates.Clear();
        await SaveAsync(proxmox, await ReadProxmoxAsync());
        Assert.StartsWith("ap-hall", Assert.Single(await AlertsAsync()));
        Assert.Equal(1, await SolvedAsync());
    }

    [Fact]
    public async Task Losing_the_right_to_see_updates_solves_nothing()
    {
        var source = await SourceAsync(SourceKind.Proxmox, "Hosts");
        _proxmox.Updates.Add(("zlib1g", "1.3-1", "1.3-2"));
        await SaveAsync(source, await ReadProxmoxAsync());
        Assert.Single(await AlertsAsync());
        _proxmox.HidesUpdates = true;
        await SaveAsync(source, await ReadProxmoxAsync());
        Assert.Empty(await AlertsAsync());
        Assert.Equal(0, await SolvedAsync());
    }

    [Fact]
    public async Task An_agent_knows_more_so_the_source_is_not_counted()
    {
        var source = await SourceAsync(SourceKind.Proxmox, "Hosts");
        _proxmox.Updates.Add(("zlib1g", "1.3-1", "1.3-2"));
        await SaveAsync(source, await ReadProxmoxAsync());
        Assert.Single(await AlertsAsync());

        var agent = await SourceAsync(SourceKind.Agent, "pve1");
        await QueryAsync(async db =>
        {
            var record = await db.Records.AsNoTracking().SingleAsync(r => r.Key == "node/pve1", Ct);
            db.Records.Add(new() { SourceId = agent, Key = "host", DeviceId = record.DeviceId, Facts = new("host"), LastSeenAt = DateTimeOffset.UtcNow });
            db.Machines.Add(new() { SourceId = agent, System = "debian", Release = "trixie" });
            return await db.SaveChangesAsync(Ct);
        });
        Assert.Empty(await AlertsAsync());
        Assert.Equal(0, await SolvedAsync()); // it isn't installed, only told by another
        Assert.DoesNotContain("pve1", await (await _app.SignedInAsync(Role.Operator)).GetStringAsync("/software/devices", Ct));
    }

    [Fact]
    public async Task A_date_that_a_person_entered_gives_an_alert()
    {
        await _app.ReadyAsync();
        var browser = await _app.SignedInAsync(Role.Operator);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var created = await browser.SubmitAsync("/devices/new", new() { ["Input.Name"] = "sw-old", ["Input.SupportEndsOn"] = $"{today.AddDays(200):yyyy-MM-dd}" });
        var page = created.Headers.Location!.ToString();
        Task<HttpResponseMessage> EndsAsync(DateOnly? on) => browser.SubmitAsync(page + "/edit", new() { ["Input.Name"] = "sw-old", ["Input.SupportEndsOn"] = on is null ? "" : $"{on:yyyy-MM-dd}" });
        Assert.Empty(await AlertsAsync(AlertKind.EndOfSupport));

        await EndsAsync(today.AddDays(30));
        Assert.StartsWith("The support of sw-old ends soon", Assert.Single(await AlertsAsync(AlertKind.EndOfSupport)));
        Assert.Contains("Ends soon", await browser.GetStringAsync(page, Ct));
        Assert.Equal(page, (await QueryAsync(db => db.Alerts.SingleAsync(a => a.Kind == AlertKind.EndOfSupport, Ct))).Link(new()));

        await EndsAsync(today.AddDays(-30));
        Assert.StartsWith("The support of sw-old has ended", Assert.Single(await AlertsAsync(AlertKind.EndOfSupport)));
        Assert.Contains("Support has ended", await browser.GetStringAsync(page, Ct));

        await EndsAsync(null);
        Assert.Empty(await AlertsAsync(AlertKind.EndOfSupport));
        Assert.DoesNotContain("Support ends", await browser.GetStringAsync(page, Ct));
    }

    [Fact]
    public async Task The_end_of_support_is_known_without_an_agent()
    {
        var source = await SourceAsync(SourceKind.ProxmoxBackup, "Backups");
        await SaveAsync(source, await ReadPbsAsync());
        var list = VulnerabilityLists.ReadCycles($$"""[{"cycle":"5","releaseDate":"2026-08-01","eol":false},{"cycle":"4","releaseDate":"2025-08-06","eol":"{{_now.AddDays(20):yyyy-MM-dd}}"}]""", SystemRelease.ProxmoxBackup, "Proxmox Backup Server");
        await QueryAsync(db => { db.SystemReleases.AddRange(list); return db.SaveChangesAsync(Ct); });

        var alert = Assert.Single(await AlertsAsync(AlertKind.EndOfSupport));
        Assert.StartsWith("The support of Proxmox Backup Server 4 on pbs1 ends soon", alert);
        Assert.Contains("Proxmox Backup Server 5 is available", alert);
        var browser = await _app.SignedInAsync(Role.Operator);
        var device = await QueryAsync(db => db.Records.Select(r => r.DeviceId).SingleAsync(Ct));
        Assert.Contains("https://pbs.proxmox.com/wiki/Upgrade_from_4_to_5", await browser.GetStringAsync($"/devices/{device}", Ct));
        Assert.Equal($"/devices/{device}", (await QueryAsync(db => db.Alerts.SingleAsync(a => a.Kind == AlertKind.EndOfSupport, Ct))).Link(new()));
    }
}
