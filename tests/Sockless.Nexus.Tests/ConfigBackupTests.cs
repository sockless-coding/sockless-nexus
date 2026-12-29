using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Alerts;
using Sockless.Nexus.Integrations.Juniper;
using Sockless.Nexus.Integrations.PfSense;

namespace Sockless.Nexus.Tests;

/// <summary>What is shown of a configuration, and how two are compared.</summary>
public sealed class ConfigTextTests
{
    private const string Secret = "mustnotbeshown";

    private static string Xml(string inside) => $"<?xml version=\"1.0\"?><pfsense>{inside}</pfsense>";
    private static List<ConfigLine> PfSense(string inside) => ConfigText.Lines(ConfigFormat.PfSense, Xml(inside));

    [Theory]
    [InlineData("<system><user><name>admin</name><bcrypt-hash>mustnotbeshown</bcrypt-hash></user></system>")]
    [InlineData("<openvpn><openvpn-server><tls>mustnotbeshown</tls></openvpn-server></openvpn>")]
    [InlineData("<cert><refid>1</refid><prv>mustnotbeshown</prv></cert>")]
    [InlineData("<wg><privatekeys><item>mustnotbeshown</item></privatekeys></wg>")]
    [InlineData("<ipsec><phase1><pre-shared-key>mustnotbeshown</pre-shared-key></phase1></ipsec>")]
    [InlineData("<snmpd><rocommunity>mustnotbeshown</rocommunity></snmpd>")]
    [InlineData("<dyndns><updateurl>https://me:mustnotbeshown@example.com/</updateurl></dyndns>")]
    [InlineData("<x><custom_options><![CDATA[auth-pass\npassword mustnotbeshown]]></custom_options></x>")]
    [InlineData("<x><blob>mustnotbeshown0123456789</blob></x>")]
    [InlineData("<x><field note=\"mustnotbeshown\">1</field></x>")]
    public void Secrets_of_pfsense_are_hidden(string inside)
    {
        var lines = PfSense(inside);
        Assert.DoesNotContain(lines, l => l.Shown.Contains(Secret));
        Assert.Contains(lines, l => l.Shown.Contains(ConfigText.Hidden) && l.Raw.Contains(Secret));
    }

    [Theory]
    [InlineData("encrypted-password \"$1$mustnotbeshown\"; ## SECRET-DATA")]
    [InlineData("community mustnotbeshown {")]
    [InlineData("authentication-key \"$9$mustnotbeshown\";")]
    [InlineData("secret \"mustnotbeshown\"; ## SECRET-DATA")]
    [InlineData("odd-thing \"mustnotbeshown\"; ## SECRET-DATA")]
    [InlineData("simple-thing \"$9$mustnotbeshown\";")]
    [InlineData("pre-shared-key ascii-text \"mustnotbeshown\";")]
    public void Secrets_of_junos_are_hidden(string line)
    {
        var shown = Assert.Single(ConfigText.Lines(ConfigFormat.Junos, "    " + line)).Shown;
        Assert.DoesNotContain(Secret, shown);
        Assert.Contains(ConfigText.Hidden, shown);
    }

    [Fact]
    public void Everything_else_can_be_read()
    {
        Assert.Equal(["<system>", "  <hostname>fw</hostname>", "  <domain>example.com</domain>", "  <enable/>", "</system>"], PfSense("<revision><time>1</time></revision><system><hostname>fw</hostname><domain>example.com</domain><enable></enable></system>").Select(l => l.Shown));
        const string junos = "interfaces {\n    ge-0/0/1 {\n        description \"to the desk\";\n    }\n}";
        Assert.Equal(junos.Split('\n'), ConfigText.Lines(ConfigFormat.Junos, "## Last commit: today\n" + junos).Select(l => l.Shown));
        Assert.Equal("Last commit: today", ConfigText.Note(ConfigFormat.Junos, "## Last commit: today\n" + junos));
        Assert.Equal("admin@192.0.2.5: saved", ConfigText.Note(ConfigFormat.PfSense, Xml("<revision><description>admin@192.0.2.5: saved</description></revision>")));
        var broken = Assert.Throws<FormatException>(() => PfSense($"<a>{Secret}</b>"));
        Assert.DoesNotContain(Secret, broken.ToString());
        Assert.Throws<FormatException>(() => ConfigText.Lines(ConfigFormat.PfSense, "<!DOCTYPE x [<!ENTITY y \"z\">]><pfsense>&y;</pfsense>"));
    }

    [Fact]
    public void A_change_is_shown_with_what_is_around_it()
    {
        static string Rules(string third, string secret) => $"<filter>{string.Concat(Enumerable.Range(1, 20).Select(i => $"<rule>{(i == 3 ? third : $"r{i}")}</rule>"))}</filter><end><password>{secret}</password></end>";
        var hunks = ConfigText.Hunks(PfSense(Rules("old", "a")), PfSense(Rules("new", "b")));
        Assert.Equal(["filter", "end"], hunks.Select(h => h.Path));
        Assert.Equal([(LineChange.Same, "<filter>"), (LineChange.Same, "  <rule>r1</rule>"), (LineChange.Same, "  <rule>r2</rule>"), (LineChange.Removed, "  <rule>old</rule>"), (LineChange.Added, "  <rule>new</rule>"), (LineChange.Same, "  <rule>r4</rule>")], hunks[0].Lines.Take(6));
        // Only the hidden part differs, and that still shows as a change.
        Assert.Equal(2, hunks[1].Lines.Count(l => l.Text == "  <password>(hidden)</password>"));
        Assert.Null(ConfigText.Count(PfSense(Rules("x", "a")), PfSense("<revision><time>9</time></revision>" + Rules("x", "a"))));
        Assert.Equal((2, 2), ConfigText.Count(PfSense(Rules("old", "a")), PfSense(Rules("new", "b"))));
    }

    /// <summary>Whatever changed: without the added lines it is the old one, and without the removed ones the new one.</summary>
    [Fact]
    public void Both_sides_can_be_made_from_the_comparison()
    {
        var random = new Random(17);
        for (var round = 0; round < 300; round++)
        {
            List<ConfigLine> Some() => [.. Enumerable.Range(0, random.Next(12)).Select(_ => $"{(char)('a' + random.Next(4))}").Select(t => new ConfigLine(t, t, ""))];
            var (before, after) = (Some(), Some());
            // With room around it for one hunk to have it all.
            var hunks = ConfigText.Hunks(before, after);
            var (added, removed) = ConfigText.Count(before, after) ?? (0, 0);
            Assert.Equal(after.Count - before.Count, added - removed);
            Assert.Equal((added, removed), (hunks.Sum(h => h.Lines.Count(l => l.Change == LineChange.Added)), hunks.Sum(h => h.Lines.Count(l => l.Change == LineChange.Removed))));
            Assert.True(added + removed == Shortest(before, after), $"{string.Concat(before.Select(l => l.Raw))} {string.Concat(after.Select(l => l.Raw))}");
            foreach (var hunk in hunks)
            {
                Assert.Contains(string.Concat(hunk.Lines.Where(l => l.Change != LineChange.Added).Select(l => l.Text)), string.Concat(before.Select(l => l.Raw)));
                Assert.Contains(string.Concat(hunk.Lines.Where(l => l.Change != LineChange.Removed).Select(l => l.Text)), string.Concat(after.Select(l => l.Raw)));
            }
        }

        var (many, others) = (Enumerable.Range(0, 5000).Select(i => new ConfigLine($"a{i}", "", "")).ToList(), Enumerable.Range(0, 5000).Select(i => new ConfigLine($"b{i}", "", "")).ToList());
        Assert.Equal((5000, 5000), ConfigText.Count(many, others)); // gives up looking, and is still right

        static int Shortest(List<ConfigLine> a, List<ConfigLine> b)
        {
            var same = new int[a.Count + 1, b.Count + 1];
            for (var i = 1; i <= a.Count; i++)
                for (var j = 1; j <= b.Count; j++)
                    same[i, j] = a[i - 1].Raw == b[j - 1].Raw ? same[i - 1, j - 1] + 1 : Math.Max(same[i - 1, j], same[i, j - 1]);
            return a.Count + b.Count - (2 * same[a.Count, b.Count]);
        }
    }
}

public sealed class ConfigReaderTests(PfSenseFixture firewalls, JunosFixture switches)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_file_of_pfsense_comes_exactly_as_it_is()
    {
        await using var pfsense = await firewalls.StartAsync(PfSenseFixture.Old);
        var connection = await pfsense.ConnectionAsync();
        var text = await new PfSenseConfig().ReadAsync(connection, Ct);
        Assert.Equal(await pfsense.RunAsync("cat /cf/conf/config.xml"), text);
        Assert.DoesNotContain(ConfigText.Lines(ConfigFormat.PfSense, text), l => l.Shown.Contains("must-not-leave"));

        // Collecting still leaves the secrets there.
        await pfsense.WriteAsync("/cf/conf/config.xml", "<pfsense><system>");
        Assert.Contains("could not be read completely", (await Assert.ThrowsAsync<SourceException>(() => new PfSenseConfig().ReadAsync(connection, Ct))).Message);
    }

    [Fact]
    public async Task The_active_configuration_of_junos_comes_as_text()
    {
        await using var junos = await switches.StartAsync();
        var connection = await junos.ConnectionAsync();
        var text = await new JuniperConfig().ReadAsync(connection, Ct);
        Assert.Equal((await junos.RunAsync("cat /fake/committed.txt")).Trim('\n') + "\n", text);
        Assert.DoesNotContain(ConfigText.Lines(ConfigFormat.Junos, text), l => l.Shown.Contains("notbeshown"));

        await junos.WriteAsync("/fake/committed.txt", "");
        Assert.Contains("view-configuration", (await Assert.ThrowsAsync<SourceException>(() => new JuniperConfig().ReadAsync(connection, Ct))).Message);
    }
}

/// <summary>From turning it on to the file, with a made-up device.</summary>
public sealed class ConfigBackupTests : IAsyncDisposable
{
    private sealed class FakeReader : IConfigReader
    {
        public SourceKind Kind => SourceKind.Juniper;
        public ConfigFormat Format => ConfigFormat.Junos;
        public string Extension => "conf";
        public string[] Steps => ["A step"];
        public string Restore => "Paste it.";
        public string? Text { get; set; }
        public int Asked;

        public Task<string> ReadAsync(SourceConnection connection, CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            return Text is { } text ? Task.FromResult(text) : throw new SourceException("It is out of reach.");
        }
    }

    private readonly FakeReader _reader = new() { Text = "## Last commit: now by admin\nhost-name <sw>;\nsecret \"mustnotbeshown\";\n" };
    private readonly NexusApp _app;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ConfigBackupTests(PostgresFixture postgres) => _app = new(postgres.NewDatabase(), services: s => s.RemoveAll<IConfigReader>().AddSingleton<IConfigReader>(_reader));
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private async Task<Source> AddAsync(SourceKind kind)
    {
        await _app.ReadyAsync();
        // Not due for a long time, so that nothing tries to collect from it.
        var source = new Source { Name = "sw/1", Kind = kind, Address = "ssh://192.0.2.2:830/", Fields = _app.Services.GetRequiredService<SecretVault>().Protect([]), Enabled = true, NextRunAt = DateTimeOffset.UtcNow.AddDays(1) };
        await QueryAsync(db => { db.Sources.Add(source); return db.SaveChangesAsync(Ct); });
        return source;
    }

    /// <summary>Asks for one, and waits until it is done.</summary>
    private async Task<Source> NowAsync(HttpClient admin, string url)
    {
        var before = _reader.Asked;
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync(url, [], "?handler=Now")).StatusCode);
        return await DoneAsync(before);
    }

    private async Task<Source> DoneAsync(int before)
    {
        for (var i = 0; i < 400; i++, await Task.Delay(25, Ct))
            if (_reader.Asked > before && await QueryAsync(db => db.Sources.AsNoTracking().SingleAsync(Ct)) is { } source && source.NextBackupAt > DateTimeOffset.UtcNow)
                return source;
        throw new TimeoutException("No backup was made.");
    }

    [Fact]
    public async Task Copies_are_made_compared_downloaded_and_deleted()
    {
        var source = await AddAsync(SourceKind.Juniper);
        var url = $"/sources/{source.Id}/backups";
        var admin = await _app.SignedInAsync(Role.Admin);
        Assert.Contains(url, await admin.GetStringAsync($"/sources/{source.Id}", Ct));
        Assert.Contains("A step", await admin.GetStringAsync(url, Ct));
        Assert.Equal(0, _reader.Asked); // off until somebody turns it on

        Assert.Contains("password is wrong", await (await admin.SubmitAsync(url, new() { ["password"] = "no" }, "?handler=TurnOn")).TextAsync());
        Assert.False((await QueryAsync(db => db.Sources.AsNoTracking().SingleAsync(Ct))).BackupsEnabled);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync(url, new() { ["password"] = NexusApp.Password }, "?handler=TurnOn")).StatusCode);
        await DoneAsync(0);

        // The same again is no new copy.
        _reader.Text = _reader.Text!.Replace("now by admin", "later by admin");
        await NowAsync(admin, url);
        var first = await QueryAsync(db => db.ConfigBackups.AsNoTracking().SingleAsync(Ct));
        Assert.True(first.CheckedAt > first.TakenAt);
        Assert.Equal(("Last commit: now by admin", null), (first.Note, first.Added));
        Assert.DoesNotContain("mustnotbeshown", Encoding.Latin1.GetString(first.Content));

        _reader.Text = "host-name <sw>;\nsecret \"mustnotbeshown2\";\nmore yes;\n";
        await NowAsync(admin, url);
        var second = await QueryAsync(db => db.ConfigBackups.AsNoTracking().OrderByDescending(b => b.TakenAt).FirstAsync(Ct));
        Assert.Equal((2, 1), (second.Added, second.Removed));
        Assert.Contains("2 lines added, 1 removed", (await QueryAsync(db => db.Events.AsNoTracking().SingleAsync(e => e.Kind == EventKind.Changed, Ct))).Text);
        Assert.Contains("2 added, 1 removed", await admin.GetStringAsync(url, Ct));
        var html = await admin.GetStringAsync($"{url}/{second.Id}", Ct);
        Assert.Contains("<pre>  host-name <sw>;\n<del>- secret (hidden);</del>\n<ins>secret (hidden);</ins>\n<ins>more yes;</ins>\n</pre>", WebUtility.HtmlDecode(html));
        Assert.Contains("host-name &lt;sw&gt;;", html);
        Assert.DoesNotContain("mustnotbeshown", html);
        Assert.Contains("oldest copy", await admin.GetStringAsync($"{url}/{first.Id}", Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/sources/{Guid.NewGuid()}/backups/{first.Id}", Ct)).StatusCode);

        // The file has everything in it, and that it was taken is written down.
        var file = await admin.SubmitAsync($"{url}/{second.Id}", [], "?handler=Download");
        Assert.Equal(_reader.Text, await file.Content.ReadAsStringAsync(Ct));
        Assert.StartsWith("sw-1-", file.Content.Headers.ContentDisposition!.FileName);
        Assert.True(file.Headers.CacheControl!.NoStore);
        // Who is asked for the password and doesn't have it, gets nothing. With it, the page comes back to download from.
        var asked = await (await admin.SubmitAsync($"{url}/{second.Id}", new() { ["password"] = "no" }, "?handler=Download")).TextAsync();
        Assert.Contains("Confirm with your password", asked);
        Assert.DoesNotContain("mustnotbeshown", asked);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync($"{url}/{second.Id}", new() { ["password"] = NexusApp.Password }, "?handler=Download")).StatusCode);
        Assert.Equal(1, await QueryAsync(db => db.Audit.CountAsync(a => a.Action == "backup.downloaded", Ct)));

        await admin.SubmitAsync(url, [], "?handler=Delete");
        Assert.Equal(0, await QueryAsync(db => db.ConfigBackups.CountAsync(Ct)));
        await admin.SubmitAsync(url, [], "?handler=TurnOff");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.SubmitAsync(url, [], "?handler=Now")).StatusCode);
    }

    [Fact]
    public async Task Failures_keep_the_copies_and_give_an_alert()
    {
        var source = await AddAsync(SourceKind.Juniper);
        var url = $"/sources/{source.Id}/backups";
        var admin = await _app.SignedInAsync(Role.Admin);
        await admin.SubmitAsync(url, new() { ["password"] = NexusApp.Password }, "?handler=TurnOn");
        await DoneAsync(0);
        async Task<List<Problem>> ProblemsAsync()
        {
            await using var scope = _app.Services.CreateAsyncScope();
            return [.. (await scope.ServiceProvider.GetRequiredService<FindProblems>().LookAsync(DateTimeOffset.UtcNow, Ct)).Where(p => p.Kind == AlertKind.Backup)];
        }

        _reader.Text = null;
        Assert.Equal((1, "It is out of reach."), ((await NowAsync(admin, url)) is var failed ? failed.BackupFailures : 0, failed.BackupProblem));
        Assert.Empty(await ProblemsAsync());
        await NowAsync(admin, url);
        Assert.Contains("out of reach", Assert.Single(await ProblemsAsync()).Message);
        Assert.Contains("The last backup failed", await admin.GetStringAsync(url, Ct));
        Assert.Equal(1, await QueryAsync(db => db.ConfigBackups.CountAsync(Ct)));
        _reader.Text = "x;";
        Assert.Equal(0, (await NowAsync(admin, url)).BackupFailures);
        Assert.Empty(await ProblemsAsync());

        // Another address can be another device.
        await QueryAsync(db => db.Sources.ExecuteUpdateAsync(s => s.SetProperty(x => x.Pin, "SHA256:x"), Ct));
        var form = new Dictionary<string, string> { ["Input.Name"] = "sw", ["Input.Address"] = "other.example.com", ["Input.IntervalMinutes"] = "15", ["Input.Fields[user]"] = "nexus" };
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync($"/sources/{source.Id}/edit", form)).StatusCode);
        Assert.False((await QueryAsync(db => db.Sources.AsNoTracking().SingleAsync(Ct))).BackupsEnabled);
    }

    [Fact]
    public async Task Only_an_admin_gets_there_and_only_where_it_is_possible()
    {
        var source = await AddAsync(SourceKind.Juniper);
        var copy = new ConfigBackup { SourceId = source.Id, Format = ConfigFormat.Junos, TakenAt = DateTimeOffset.UtcNow, Content = _app.Services.GetRequiredService<SecretVault>().ProtectFile("a;") };
        await QueryAsync(db => { db.ConfigBackups.Add(copy); return db.SaveChangesAsync(Ct); });
        var url = $"/sources/{source.Id}/backups";
        foreach (var address in (string[])[url, $"{url}/{copy.Id}"])
        {
            Assert.Equal("/sign-in", (await _app.Browser().GetAsync(address, Ct)).Headers.Location?.AbsolutePath);
            foreach (var role in (Role[])[Role.Viewer, Role.Operator])
            {
                var browser = await _app.SignedInAsync(role);
                Assert.Equal("/access-denied", (await browser.GetAsync(address, Ct)).Headers.Location?.AbsolutePath);
                Assert.Equal("/access-denied", (await browser.PostAsync(address + "?handler=Download", null, Ct)).Headers.Location?.AbsolutePath);
            }
        }
        Assert.DoesNotContain(url, await (await _app.SignedInAsync(Role.Operator)).GetStringAsync($"/sources/{source.Id}", Ct));

        var proxmox = new Source { Name = "pve", Kind = SourceKind.Proxmox, Address = "https://192.0.2.5:8006/" };
        await QueryAsync(db => { db.Sources.Add(proxmox); return db.SaveChangesAsync(Ct); });
        Assert.Equal(HttpStatusCode.NotFound, (await (await _app.SignedInAsync(Role.Admin)).GetAsync($"/sources/{proxmox.Id}/backups", Ct)).StatusCode);
    }
}
