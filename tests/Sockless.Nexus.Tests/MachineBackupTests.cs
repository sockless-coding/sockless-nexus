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
using Sockless.Nexus.Integrations.Veeam;

namespace Sockless.Nexus.Tests;

public sealed class MachineBackupTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly FakeProxmox _proxmox = new();
    private readonly FakeProxmoxBackup _pbs = new();
    private readonly FakeVeeam _veeam = new();
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _proxmox.StartAsync();
        await _pbs.StartAsync();
        await _veeam.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _proxmox.DisposeAsync();
        await _pbs.DisposeAsync();
        await _veeam.DisposeAsync();
    }

    private Task<Snapshot> ReadPbsAsync(string secret = FakeProxmoxBackup.Secret, string? pin = null) =>
        new ProxmoxBackupCollector().CollectAsync(new(_pbs.Address, new Dictionary<string, string> { ["token"] = FakeProxmoxBackup.Token, ["secret"] = secret }, pin ?? _pbs.Fingerprint), Ct);
    private Task<Snapshot> ReadVeeamAsync(string password = FakeVeeam.Password, string? pin = null) =>
        new VeeamCollector().CollectAsync(new(_veeam.Address, new Dictionary<string, string> { ["user"] = FakeVeeam.User, ["password"] = password }, pin ?? _veeam.Fingerprint), Ct);
    private Task<Snapshot> ReadProxmoxAsync() =>
        new ProxmoxCollector().CollectAsync(new(_proxmox.Address, new Dictionary<string, string> { ["token"] = FakeProxmox.Token, ["secret"] = FakeProxmox.Secret }, _proxmox.Fingerprint), Ct);

    private static BackupServerFact Facts(Snapshot snapshot) => Assert.Single(snapshot.Devices).BackupServer!;

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private async Task<Guid> SourceAsync(SourceKind kind, string name)
    {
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

    private async Task<List<string>> AlertsAsync(DateTimeOffset at)
    {
        await _app.Services.GetRequiredService<WatchForProblems>().CheckAsync(at, Ct);
        return await QueryAsync(db => db.Alerts.Where(a => a.OpenedAt != null && (a.Kind == AlertKind.BackupServer || a.Kind == AlertKind.OldBackup)).OrderBy(a => a.Title).Select(a => a.Title).ToListAsync(Ct));
    }

    [Fact]
    public async Task Reads_a_Proxmox_Backup_Server()
    {
        _pbs.Stores["main"].AddRange([new("vm", "100", Now.AddDays(-2), Verified: "failed"), new("vm", "100", Now.AddDays(-1), Verified: "ok", Comment: "web"), new("vm", "100", Now, Size: null), new("ct", "103", Now.AddDays(-1), Space: "lab/a"), new("host", "laptop", Now.AddDays(-1), Verified: "failed")]);
        var snapshot = await ReadPbsAsync();
        Assert.Empty(snapshot.Problems);
        var device = Assert.Single(snapshot.Devices);
        Assert.Equal(("server", "pbs1", "Proxmox Backup Server 4.1.2"), (device.Key, device.Name, device.Software));
        Assert.Equal("192.0.2.9", Assert.Single(Assert.Single(device.Interfaces).Addresses).Ip.ToString());

        var facts = device.BackupServer!;
        Assert.Equal(["main/host/laptop laptop  1 Failed", "main/vm/100 100 (web) qemu/100 2 Warning", "main/lab/a/ct/103 103 lxc/103 1 "], facts.Items.Select(i => $"{i.Key} {i.Name} {i.Guest} {i.Count} {i.State?.Health}"));
        Assert.Equal(Now.AddDays(-1).ToUnixTimeSeconds(), facts.Items[1].LastAt!.Value.ToUnixTimeSeconds()); // not the one that is being made
        Assert.Equal(["Weekly check OK False", "p-1 some old error True"], facts.Jobs.Select(j => $"{j.Name} {j.Result?.Text} {j.IsDisabled}"));
        Assert.Equal(40, Assert.Single(facts.Stores).Space.UsedPercent);
        Assert.All(_pbs.Requests, r => Assert.StartsWith("GET ", r));
    }

    [Fact]
    public async Task Reads_an_older_Proxmox_Backup_Server_and_says_what_is_wrong()
    {
        _pbs.IsOld = true;
        Assert.Empty((await ReadPbsAsync()).Problems);

        _pbs.Privileges.Remove("Datastore.Audit");
        Assert.Contains("Datastore.Audit", Assert.Single((await ReadPbsAsync()).Problems));

        _pbs.Requests.Clear();
        await Assert.ThrowsAsync<UntrustedSourceException>(() => ReadPbsAsync(pin: new string('A', 64)));
        Assert.Empty(_pbs.Requests);
        Assert.Contains("refused", (await Assert.ThrowsAsync<HttpStatusException>(() => ReadPbsAsync("wrong"))).Message);
    }

    [Theory]
    [InlineData("1.3-rev3")]
    [InlineData("1.2-rev1")]
    [InlineData("1.1-rev0")]
    public async Task Reads_Veeam(string revision)
    {
        (_veeam.Revision, _veeam.PageSize) = (revision, 2);
        _veeam.Objects.AddRange([
            new("web") { Points = { (Now.AddDays(-3), false, false, "Clean"), (Now.AddDays(-1), false, false, "Clean"), (Now, false, true, "Clean") } },
            new("mail") { Points = { (Now.AddDays(-1), true, false, "Clean") } },
            new("files") { Points = { (Now.AddDays(-1), false, false, "Infected") } },
            new("nothing left")]);
        var snapshot = await ReadVeeamAsync();
        Assert.Empty(snapshot.Problems);
        var facts = Facts(snapshot);
        Assert.Equal(["files 1 Failed", "mail 1 Failed", "web 2 "], facts.Items.Select(i => $"{i.Name} {i.Count} {i.State?.Health}"));
        Assert.Equal(Now.AddDays(-1), facts.Items[2].LastAt);
        Assert.All(facts.Items, i => Assert.Null(i.Guest));
        Assert.Equal(["Main repository 40", "Cloud "], facts.Stores.Select(s => $"{s.Space.Name} {s.Space.UsedPercent}"));
        var job = Assert.Single(facts.Jobs);
        Assert.Equal(("Nightly", "VMware backup", Health.Good, new DateTimeOffset(2026, 12, 30, 21, 0, 0, TimeSpan.Zero)), (job.Name, job.What, job.Result!.Health, job.LastRunAt));

        // Signing in and out is all that it sends.
        Assert.Equal(["POST /api/oauth2/logout", "POST /api/oauth2/token"], _veeam.Requests.Where(r => !r.StartsWith("GET ", StringComparison.Ordinal)).Distinct().Order());
    }

    [Fact]
    public async Task Says_what_is_wrong_with_Veeam()
    {
        await Assert.ThrowsAsync<UntrustedSourceException>(() => ReadVeeamAsync(pin: new string('A', 64)));
        Assert.Empty(_veeam.Requests);
        Assert.Contains("refused", (await Assert.ThrowsAsync<SourceException>(() => ReadVeeamAsync("wrong"))).Message);
        Assert.Single(_veeam.Requests); // a wrong password is not tried again, or the account could be locked

        // Half of it would look as if backups were gone.
        _veeam.Objects.Add(new("web") { Points = { (Now, false, false, "Clean") } });
        _veeam.FailsPoints = true;
        await Assert.ThrowsAsync<HttpStatusException>(() => ReadVeeamAsync());
        Assert.Equal("POST /api/oauth2/logout", _veeam.Requests.Last());
    }

    [Theory]
    [InlineData("pbs.example.com", "https://pbs.example.com:8007/", "https://pbs.example.com:9419/")]
    [InlineData("https://pbs.example.com:443/#x", "https://pbs.example.com:443/", "https://pbs.example.com:443/")]
    [InlineData("http://pbs.example.com", null, null)]
    public void Addresses(string text, string? pbs, string? veeam) => Assert.Equal((pbs, veeam), (new ProxmoxBackupCollector().ParseAddress(text), new VeeamCollector().ParseAddress(text)));

    [Fact]
    public async Task Shows_which_machines_have_a_recent_backup_and_which_have_none()
    {
        await _app.ReadyAsync();
        _proxmox.Guests.AddRange([new(100, "web"), new(101, "database"), new(102, "forgotten"), new(103, "dns") { Type = "lxc" }]);
        // 103 is a container there, and a virtual machine in the backup. That is another machine.
        _pbs.Stores["main"].AddRange([new("vm", "100", Now.AddHours(-1)), new("vm", "101", Now.AddDays(-30)), new("vm", "103", Now.AddHours(-1), Comment: "dns"), new("host", "laptop", Now.AddDays(-10)), new("host", "thrown-away", Now.AddDays(-300))]);
        _veeam.Objects.Add(new("forgotten") { Points = { (Now, false, false, "Clean") } });
        await SaveAsync(await SourceAsync(SourceKind.Proxmox, "Cluster"), await ReadProxmoxAsync());
        await SaveAsync(await SourceAsync(SourceKind.ProxmoxBackup, "Backups"), await ReadPbsAsync());
        await SaveAsync(await SourceAsync(SourceKind.Veeam, "Veeam"), await ReadVeeamAsync());

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<BackupReader>().ReadAsync(Ct);
            Assert.Equal(["100 web", "101 database"], result.Entries.Where(e => e.Machine is not null).Select(e => $"{e.Item.Name} {e.Machine!.Name}"));
            Assert.Equal(["dns", "forgotten"], result.Without.Select(d => d.Name)); // a name is not enough
        }
        Assert.Equal(["There is no recent backup of database", "There is no recent backup of laptop"], await AlertsAsync(Now));

        var viewer = await _app.SignedInAsync(Role.Viewer);
        foreach (var (url, text) in new[] { ("/backups", "Too old"), ("/backups?view=without", "forgotten"), ("/backups?view=jobs", "Weekly check"), ("/backups?view=stores", "Main repository") })
            Assert.Contains(text, await viewer.GetStringAsync(url, Ct));
        async Task<string> PageAsync(string name) => await viewer.GetStringAsync($"/devices/{await QueryAsync(db => db.Devices.Where(d => d.Discovered.Name == name).Select(d => d.Id).FirstAsync(Ct))}", Ct);
        Assert.Contains("has no backup of it", await PageAsync("dns"));
        Assert.Contains("Too old", await PageAsync("database"));
        Assert.Contains("/backups?view=stores", await PageAsync("pbs1"));

        // A second cluster with the same number: now nobody can tell.
        foreach (var guest in _proxmox.Guests)
            (guest.Uuid, guest.Mac) = (Guid.NewGuid(), guest.Mac.Replace("02:00:00:00:10", "02:00:00:00:20"));
        await SaveAsync(await SourceAsync(SourceKind.Proxmox, "Other cluster"), await ReadProxmoxAsync());
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<BackupReader>().ReadAsync(Ct);
            Assert.DoesNotContain(result.Entries, e => e.Machine is not null);
            Assert.Equal((0, 8), (result.Without.Count, result.Unclear));
        }
    }

    [Fact]
    public async Task Gives_alerts_that_end_when_it_is_solved()
    {
        await _app.ReadyAsync();
        var source = await SourceAsync(SourceKind.ProxmoxBackup, "Backups");
        _pbs.Stores["main"].Add(new("vm", "100", Now.AddHours(-1), Verified: "failed"));
        (_pbs.VerifyResult, _pbs.Used) = ("verification failed - please check the log", 950_000_000_000);
        await SaveAsync(source, await ReadPbsAsync());
        string[] all = ["A backup of 100 on Backups is not good", "The job Weekly check on Backups failed", "The store main on Backups is nearly full"];
        Assert.Equal(all, await AlertsAsync(Now));

        // While the job runs again, nothing is known. That solves nothing.
        _pbs.VerifyResult = null;
        await SaveAsync(source, await ReadPbsAsync());
        Assert.Equal(all, await AlertsAsync(Now.AddMinutes(20)));

        _pbs.VerifyResult = "OK";
        _pbs.Used = 100_000_000_000;
        _pbs.Stores["main"][0] = _pbs.Stores["main"][0] with { Verified = "ok" };
        await SaveAsync(source, await ReadPbsAsync());
        Assert.Empty(await AlertsAsync(Now.AddMinutes(40)));
        Assert.Equal(3, await QueryAsync(db => db.Events.CountAsync(e => e.Kind == EventKind.Solved, Ct)));

        _pbs.Error = "unable to open chunk store";
        await SaveAsync(source, await ReadPbsAsync());
        Assert.Equal(["The store main on Backups can't be used"], await AlertsAsync(Now.AddMinutes(60)));
    }

    [Fact]
    public async Task Keeps_what_was_known_of_a_store_that_cannot_be_read()
    {
        await _app.ReadyAsync();
        var source = await SourceAsync(SourceKind.ProxmoxBackup, "Backups");
        _pbs.Stores["main"].Add(new("vm", "100", Now.AddHours(-1)));
        await SaveAsync(source, await ReadPbsAsync());
        Task<List<string>> KnownAsync() => QueryAsync(async db => (await db.Records.AsNoTracking().SingleAsync(Ct)).Facts.BackupServer!.Items.Select(i => i.Key).ToList());

        // Somebody took the disk away, twice in a row. That is no problem.
        _pbs.MountStatus = "notmounted";
        for (var i = 0; i < 2; i++)
        {
            var away = await ReadPbsAsync();
            Assert.Empty(away.Problems);
            await SaveAsync(source, away);
            Assert.Equal(["main/vm/100"], await KnownAsync());
        }
        (_pbs.MountStatus, _pbs.Maintenance) = ("mounted", "type=offline,message=moving");
        Assert.True(Assert.Single(Facts(await ReadPbsAsync()).Stores).IsUnread);
        Assert.Empty(await AlertsAsync(Now));

        (_pbs.Maintenance, _pbs.FailsToList) = (null, true);
        var partial = await ReadPbsAsync();
        Assert.Contains("main", Assert.Single(partial.Problems));
        await SaveAsync(source, partial);
        Assert.Equal(["main/vm/100"], await KnownAsync());

        // Deleted there is deleted here.
        _pbs.FailsToList = false;
        _pbs.Stores["main"].Clear();
        await SaveAsync(source, await ReadPbsAsync());
        Assert.Empty(await KnownAsync());
    }
}
