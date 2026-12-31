using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Agent;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Agents;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Tests;

/// <summary>What the agent reads, and what Nexus makes of it.</summary>
public sealed class AgentTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private readonly string _root = Directory.CreateTempSubdirectory("nexus-agent-").FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync()
    {
        Directory.Delete(_root, recursive: true);
        return _app.DisposeAsync();
    }

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    // ---- The agent ----

    private void Files(params (string Path, string Text)[] files)
    {
        foreach (var (path, text) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, path))!);
            File.WriteAllText(Path.Combine(_root, path), text);
        }
    }

    [Fact]
    public void Linux_hardware_is_read_from_files()
    {
        Files(("etc/os-release", "NAME=\"Example\"\nPRETTY_NAME=\"Example Linux 13\"\n"), ("proc/meminfo", "MemTotal:       16384000 kB\nMemFree: 1 kB\n"),
            ("proc/cpuinfo", "processor\t: 0\nmodel name\t: Example CPU\n\nprocessor\t: 1\nmodel name\t: Example CPU\n"),
            ("sys/class/dmi/id/sys_vendor", "Example Inc.\n"), ("sys/class/dmi/id/product_name", "X100\n"), ("sys/class/dmi/id/chassis_type", "23\n"),
            ("sys/block/sda/size", "2000\n"), ("sys/block/sda/dev", "8-0\n"), ("sys/block/sda/device/model", "Disk One  \n"), ("sys/block/sda/queue/rotational", "0\n"), ("run/udev/data/b8-0", "E:ID_SERIAL_SHORT=D1\n"),
            ("sys/block/sr0/size", "2000\n"), ("sys/block/sr0/device/model", "DVD\n"), ("sys/block/dm-0/size", "2000\n"));
        List<string> notes = [];
        var host = new LinuxHost(_root).Read(notes)!;
        Assert.Equal((HostForm.Server, "Example Inc.", "X100", "Example Linux 13", "Example CPU", 2, 16384000L * 1024), (host.Form, host.Manufacturer, host.Model, host.Software, host.Processor, host.Cores, host.MemoryBytes));
        Assert.Equal(new DiskReport("sda", "Disk One", "D1", 1024000, true), Assert.Single(host.Disks));
        Assert.Contains("needs root", Assert.Single(notes)); // says so instead of failing

        Files(("sys/class/dmi/id/product_serial", "SN-1\n"), ("sys/class/dmi/id/product_uuid", "11111111-2222-3333-4444-555555555555\n"));
        host = new LinuxHost(_root).Read(notes = [])!;
        Assert.Equal(("SN-1", Guid.Parse("11111111-2222-3333-4444-555555555555"), 0), (host.SerialNumber, host.SystemId, notes.Count));

        // In a container, all of that belongs to the machine below it.
        Files(("run/systemd/container", "lxc"));
        host = new LinuxHost(_root).Read([])!;
        Assert.Equal((null, null, null, 0, "Example Linux 13"), (host.SerialNumber, host.SystemId, host.Model, host.Disks.Count, host.Software));
        Files((".dockerenv", ""));
        Assert.Null(new LinuxHost(_root).Read([]));
        new LinuxHost(_root).HandOverIdentity(_root);
        Assert.False(File.Exists(Path.Combine(_root, "identity.json")));
    }

    [Fact]
    public void The_firmware_table_of_windows_is_read()
    {
        static byte[] Entry(byte type, byte[] body, params string[] strings) => [type, (byte)(body.Length + 4), 0, 0, .. body, .. strings.SelectMany(s => (byte[])[.. Encoding.UTF8.GetBytes(s), 0]), .. strings.Length == 0 ? new byte[2] : new byte[1]];
        var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        byte[] table = [.. new byte[8], .. Entry(0, [0, 0]), .. Entry(1, [1, 2, 0, 3, .. id.ToByteArray(), 6, 0, 0], "Example Inc.", "X100", "SN-1"), .. Entry(3, [1, 0x83, 0], "Example"), .. Entry(127, [])];
        Assert.Equal(new Smbios("Example Inc.", "X100", "SN-1", id, 3), Smbios.Parse(table));
        for (var length = 0; length < table.Length; length++)
            Smbios.Parse(table.AsSpan(0, length)); // cut off anywhere, it doesn't fail
    }

    [Fact]
    public void Neighbours_and_scans_are_understood()
    {
        // Made up, in the form that lldpcli -f json0 writes.
        const string json = """{"lldp":[{"interface":[{"name":"eth0","via":"LLDP","chassis":[{"id":[{"type":"mac","value":"00:00:5e:00:53:01"}],"name":[{"value":"sw"}]}],"port":[{"id":[{"type":"ifname","value":"p1"}],"descr":[{"value":"desk"}]}]},{"name":"eth0","via":"CDPv2","chassis":[{"id":[{"type":"local","value":"x"}]}]}]}]}""";
        Assert.Equal([("eth0", new NeighbourReport("00:00:5e:00:53:01", "p1", "desk", "sw"))], Lldp.Parse(json));
        Assert.Empty(Lldp.Parse("""{"lldp":[{}]}"""));
        Assert.Equal([new("00:00:5e:00:53:02", "192.0.2.7")], Scanner.ParseArp(["IP address  HW type  Flags  HW address  Mask  Device", "192.0.2.7  0x1  0x2  00:00:5e:00:53:02  *  eth0", "192.0.2.8  0x1  0x0  00:00:00:00:00:00  *  eth0"]));
        Assert.Equal(["192.0.2.1", "192.0.2.2"], Scanner.Hosts(IPNetwork.Parse("192.0.2.0/30")).Select(a => a.ToString()));
        Assert.Equal("192.0.2.128/25", HostReader.Containing(IPAddress.Parse("192.0.2.200"), 25).ToString());
        Assert.True(HostReader.IsInside("br-0123456789ab") && !HostReader.IsInside("br-lan"));
    }

    [Fact]
    public async Task The_agent_only_scans_its_own_networks_and_only_talks_https()
    {
        var report = new AgentReport { Networks = ["192.0.2.0/24"] };
        await Scanner.ScanAsync(["198.51.100.0/24", "192.0.2.0/16", "nonsense"], report, Ct);
        Assert.Equal((3, 0), (report.Problems.Count, report.Seen.Count));
        Assert.Equal(["https://nexus.example.com", "http://localhost:5090", null, null, null],
            new[] { "https://nexus.example.com/agents", "http://localhost:5090", "http://nexus.example.com", "https://user@nexus.example.com", "nexus" }.Select(AgentConfig.ParseServer));
    }

    [Fact]
    public void The_real_reason_of_a_failed_connection_is_told() =>
        Assert.Equal("Authentication failed, see inner exception. No home.", NexusClient.Reason(new HttpRequestException("Failed.", new IOException("Authentication failed, see inner exception.", new InvalidOperationException("No home.")))));

    // ---- Updates ----

    private const string NewVersion = "2026.12.10", System = "linux-x64", Program = "sockless-nexus-agent-linux-x64";
    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static string PublicKey => Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo());

    /// <summary>A release as the workflow makes it.</summary>
    private static Dictionary<string, byte[]> Release(string version = NewVersion, ECDsa? key = null)
    {
        byte[] program = [.. Enumerable.Range(0, 200_000).Select(i => (byte)i)];
        var sums = Encoding.UTF8.GetBytes($"sockless-nexus-agent {version}\n{Convert.ToHexStringLower(SHA256.HashData(program))}  {Program}\n");
        return new() { [Program] = program, [AgentRelease.Sums] = sums, [AgentRelease.Signature] = (key ?? Key).SignData(sums, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence) };
    }

    private static (string, Func<string, CancellationToken, Task<Stream>>) Place(string name, Dictionary<string, byte[]>? files) =>
        (name, (file, _) => files is null ? throw new HttpRequestException("No route to host") : Task.FromResult<Stream>(new MemoryStream(files[file])));

    [Fact]
    public async Task An_update_comes_from_github_or_else_through_nexus()
    {
        var path = Path.Combine(_root, "new");
        foreach (var github in new[] { Release(), null, Release(key: ECDsa.Create(ECCurve.NamedCurves.nistP256)) })
        {
            await Updater.FetchAsync([Place("GitHub", github), Place("Nexus", Release())], NewVersion, "2026.12.9", System, PublicKey, path, Ct);
            Assert.Equal(Release()[Program], await File.ReadAllBytesAsync(path, Ct));
        }
    }

    [Fact]
    public async Task Only_a_newer_program_that_was_signed_for_that_version_is_accepted()
    {
        var path = Path.Combine(_root, "new");
        Task<AgentException> Refused(Dictionary<string, byte[]> files, string version = NewVersion, string current = "2026.12.9", string? key = null) =>
            Assert.ThrowsAsync<AgentException>(() => Updater.FetchAsync([Place("Nexus", files)], version, current, System, key ?? PublicKey, path, Ct));

        var changed = Release();
        changed[Program][5]++;
        Assert.Contains("not the one that was signed", (await Refused(changed)).Message);
        Assert.Contains("signature is not right", (await Refused(Release(key: ECDsa.Create(ECCurve.NamedCurves.nistP256)))).Message);
        Assert.Contains("another version", (await Refused(Release("2026.11.1"))).Message); // an old one, passed off as new
        var nonsense = Release();
        nonsense[AgentRelease.Signature] = [1, 2, 3];
        await Refused(nonsense);
        Assert.Contains("not newer", (await Refused(Release(), current: NewVersion)).Message);
        Assert.Contains("not newer", (await Refused(Release(), current: "2027.1.1")).Message);
        Assert.Contains("not made by a release", (await Refused(Release(), key: "")).Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Versions_are_compared_as_numbers()
    {
        Assert.True(AgentRelease.IsNewer("2026.12.10", "2026.12.9") && AgentRelease.IsNewer("2027.1.1", "2026.12.9"));
        foreach (var odd in new[] { "0.0.0-dev", "0.0.0", "", "2026.12", "2026.12.1.1", "2026.12.01", "2026.12.1/..", "-1.0.0" })
            Assert.False(AgentRelease.IsNewer(odd, "2026.12.9") || AgentRelease.IsNewer("2026.12.9", odd), odd);
    }

    private sealed class FakeGitHub(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.ToString());
            Assert.Null(request.Headers.Authorization); // the credential is only for Nexus
            return Task.FromResult(files.TryGetValue(request.RequestUri.Segments[^1], out var file) ? new HttpResponseMessage { Content = new ByteArrayContent(file) } : new(HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public async Task Nexus_decides_the_version_and_passes_its_files_on()
    {
        var files = Release();
        files.Remove(AgentRelease.Signature);
        var github = new FakeGitHub(files);
        await using var app = new NexusApp(postgres.NewDatabase(), services: s =>
        {
            s.AddSingleton(new NexusVersion(NewVersion));
            s.AddHttpClient<AgentDownloads>().ConfigurePrimaryHttpMessageHandler(() => github);
        });
        await app.ReadyAsync();
        var (credential, source) = (AgentSecret.Create(), new Source { Name = "server-1", Kind = SourceKind.Agent, Enabled = true });
        async Task<Domain.Agent> AgentAsync()
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            return await db.Agents.SingleAsync(Ct);
        }
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            db.Sources.Add(source);
            db.Agents.Add(new() { SourceId = source.Id, CredentialHash = AgentSecret.Hash(credential), Version = "2026.12.9", System = System, LastContactAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        var browser = app.Browser();
        async Task<HttpResponseMessage> Ask(string? with, string version, string system = System, string? problem = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, AgentProtocol.UpdatePath) { Content = JsonContent.Create(new(version, system, problem), ProtocolJson.Default.UpdateRequest) };
            request.Headers.Authorization = with is null ? null : new("Bearer", with);
            return await browser.SendAsync(request, Ct);
        }
        async Task<string?> Wanted(string version, string system = System, string? problem = null) =>
            (await (await Ask(credential, version, system, problem)).Content.ReadFromJsonAsync(ProtocolJson.Default.UpdateResponse, Ct))!.Version;
        async Task<HttpResponseMessage> Get(string? with, string file)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{AgentProtocol.UpdatePath}/{file}");
            request.Headers.Authorization = with is null ? null : new("Bearer", with);
            return await browser.SendAsync(request, Ct);
        }

        var admin = await app.SignedInAsync(Role.Admin);
        Assert.Contains("Update by hand", await admin.GetStringAsync("/agents", Ct)); // its updater never asked
        Assert.Equal(NewVersion, await Wanted("2026.12.9"));
        Assert.Contains("Updates within two hours", await admin.GetStringAsync("/agents", Ct));
        Assert.Null(await Wanted(NewVersion));
        Assert.Null(await Wanted("2027.1.1")); // Nexus wasn't updated yet, or an old backup was put back
        Assert.Null(await Wanted("0.0.0-dev"));
        Assert.Null(await Wanted("2026.12.9", "win-arm64"));

        Assert.Equal(files[Program], await (await Get(credential, Program)).Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal([AgentRelease.Address(NewVersion, Program).ToString()], github.Asked);
        Assert.Equal(HttpStatusCode.BadGateway, (await Get(credential, AgentRelease.Signature)).StatusCode);
        foreach (var other in new[] { "sockless-nexus-agent", "..%2F..%2Fother", "x" })
            Assert.Equal(HttpStatusCode.NotFound, (await Get(credential, other)).StatusCode);
        Assert.Equal(2, github.Asked.Count);
        foreach (var wrong in new[] { null, "guess" })
            Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), ((await Ask(wrong, "2026.12.9")).StatusCode, (await Get(wrong, Program)).StatusCode));

        await Wanted("2026.12.9", problem: "It <b>broke</b>\n");
        Assert.Contains("It &lt;b&gt;broke&lt;/b&gt;", await admin.GetStringAsync($"/agents/{source.Id}", Ct));

        // Turned off by an Admin, on its page.
        await admin.SubmitAsync($"/agents/{source.Id}", new() { ["interval"] = "15", ["autoUpdate"] = "false" }, "?handler=Save");
        Assert.False((await AgentAsync()).AutoUpdate);
        Assert.Null(await Wanted("2026.12.9"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(credential, Program)).StatusCode);
        await admin.SubmitAsync($"/agents/{source.Id}", new() { ["interval"] = "15", ["autoUpdate"] = "true" }, "?handler=Save");
        Assert.Equal(NewVersion, await Wanted("2026.12.9"));
    }

    // ---- Nexus ----

    [Fact]
    public async Task Every_install_command_has_a_button_to_copy_it()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        Assert.DoesNotContain("data-copy", await admin.GetStringAsync("/agents", Ct));

        var page = await (await admin.SubmitAsync("/agents", [], "?handler=Invite")).TextAsync();
        var copied = Regex.Matches(page, "data-copy=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(["install-linux", "install-windows", "install-container"], copied);
        Assert.All(copied, id => Assert.Matches($"<pre id=\"{id}\">[^<]*[0-9a-f]{{64}}", page));
    }

    private async Task<string> InviteAsync(HttpClient admin) =>
        Regex.Match(await (await admin.SubmitAsync("/agents", [], "?handler=Invite")).TextAsync(), "--token ([0-9a-f]{64})").Groups[1].Value;

    private Task<HttpResponseMessage> EnrolAsync(string token) => _app.Browser().PostAsJsonAsync(AgentProtocol.EnrolPath, new EnrolRequest(token, "server-1", "linux-x64", "1.0"), ProtocolJson.Default.EnrolRequest, Ct);

    private async Task<string> EnrolledAsync(HttpClient admin)
    {
        var response = await EnrolAsync(await InviteAsync(admin));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync(ProtocolJson.Default.EnrolResponse, Ct))!.Credential;
    }

    private async Task<HttpResponseMessage> SendAsync(string? credential, HttpContent content)
    {
        // As if the last report was longer ago. The first one may come right after enrolling.
        await QueryAsync(db => db.Agents.Where(a => a.LastReportAt != null).ExecuteUpdateAsync(a => a.SetProperty(x => x.LastReportAt, x => x.LastReportAt!.Value.AddMinutes(-1)), Ct));
        using var request = new HttpRequestMessage(HttpMethod.Post, AgentProtocol.ReportPath) { Content = content };
        if (credential is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return await _app.Browser().SendAsync(request, Ct);
    }

    private async Task<ReportResponse> ReportAsync(string credential, AgentReport report)
    {
        var response = await SendAsync(credential, JsonContent.Create(report, ProtocolJson.Default.AgentReport));
        Assert.True(response.IsSuccessStatusCode, response.StatusCode.ToString());
        return (await response.Content.ReadFromJsonAsync(ProtocolJson.Default.ReportResponse, Ct))!;
    }

    private static AgentReport Machine(string mac = "00:00:5e:00:53:10") => new()
    {
        Version = "1.0", System = "linux-x64", Networks = ["192.0.2.0/24", "10.0.0.0/8", "192.0.2.1/24"],
        Host = new()
        {
            Name = "server-1", Form = HostForm.Server, Manufacturer = "Example Inc.", Model = "X100", SerialNumber = "SN-1", Processor = "Example CPU", Cores = 8, MemoryBytes = 16L << 30,
            Disks = [new("sda", "Disk One", "D1", 1_000_000_000_000, true)], Interfaces = [new("eth0") { Mac = mac, IsUp = true, Addresses = ["192.0.2.10"] }],
        },
    };

    [Fact]
    public async Task A_machine_enrols_and_lands_on_the_device_its_mac_was_known_by()
    {
        await _app.ReadyAsync();
        var known = new Device();
        known.Entered.Name = "My server";
        known.Interfaces.Add(new() { DeviceId = known.Id, Name = "lan", Mac = MacAddress.Parse("00:00:5e:00:53:10") });
        await QueryAsync(db => { db.Devices.Add(known); return db.SaveChangesAsync(Ct); });

        var admin = await _app.SignedInAsync(Role.Admin);
        var credential = await EnrolledAsync(admin);
        Assert.Equal(15, (await ReportAsync(credential, Machine())).IntervalMinutes);
        var device = await QueryAsync(db => db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).SingleAsync(Ct));
        Assert.Equal((known.Id, "My server", "SN-1", DeviceKind.Server, "192.0.2.10"), (device.Id, device.Name, device.SerialNumber, device.Kind, device.Interfaces.Single().Addresses.Single().Ip.ToString()));
        var html = WebUtility.HtmlDecode(await admin.GetStringAsync($"/devices/{device.Id}", Ct));
        Assert.Contains("(8 threads)", html);
        Assert.Contains("1 TB", html);
        Assert.Contains("16 GB", html);

        // Nexus never signs in to it, so it doesn't belong to what has to stay reachable.
        await using var scope = _app.Services.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<TopologyReader>();
        Assert.DoesNotContain(device.Id, (await reader.ProtectAsync(await reader.ReadAsync(Ct), Ct)).Devices.Keys);

        // An agent is not something Nexus collects from.
        var agent = await QueryAsync(db => db.Sources.AsNoTracking().SingleAsync(Ct));
        Assert.DoesNotContain("server-1", await admin.GetStringAsync("/sources", Ct));
        foreach (var url in new[] { $"/sources/{agent.Id}", $"/sources/{agent.Id}/edit", "/sources/new/Agent" })
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(url, Ct)).StatusCode);

        // Its credential is worth nothing after it was removed, and the device stays.
        Assert.Contains("Reporting", await admin.GetStringAsync("/agents", Ct));
        Assert.Equal("/agents", (await admin.SubmitAsync($"/agents/{agent.Id}", [], "?handler=Delete")).Headers.Location?.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(credential, JsonContent.Create(Machine(), ProtocolJson.Default.AgentReport))).StatusCode);
        Assert.Equal((1, DeviceStatus.Active), await QueryAsync(async db => (await db.Devices.CountAsync(Ct), (await db.Devices.AsNoTracking().SingleAsync(Ct)).Status)));
        Assert.Equal(["agent.invited", "agent.enrolled", "agent.removed"], await QueryAsync(db => db.Audit.Where(a => a.Action.StartsWith("agent.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct)));
    }

    [Fact]
    public async Task An_absence_is_remembered_when_nexus_was_there_to_see_it()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var credential = await EnrolledAsync(admin);
        var workstation = Machine() with { Host = Machine().Host! with { Form = HostForm.Computer } };
        await ReportAsync(credential, workstation);
        var now = DateTimeOffset.UtcNow;
        async Task ReturnAsync(TimeSpan away, TimeSpan? seen)
        {
            await QueryAsync(db => db.Agents.ExecuteUpdateAsync(a => a.SetProperty(x => x.LastContactAt, now - away).SetProperty(x => x.SilenceSeenAt, now - seen), Ct));
            await ReportAsync(credential, workstation);
        }
        await ReturnAsync(TimeSpan.FromHours(10), null); // Nexus was off all night, and it came first
        await ReturnAsync(TimeSpan.FromHours(10), TimeSpan.FromMinutes(5)); // Nexus was off, and heard it soon after
        Assert.Equal(0, await QueryAsync(db => db.AgentAbsences.CountAsync(Ct)));

        var id = await QueryAsync(db => db.Agents.Select(a => a.SourceId).SingleAsync(Ct));
        await QueryAsync(db => { db.AgentAbsences.AddRange(new[] { 1, 2, 90 }.Select(d => new AgentAbsence { SourceId = id, From = now.AddDays(-d).AddHours(-10), Until = now.AddDays(-d) })); return db.SaveChangesAsync(Ct); });
        var url = $"/agents/{id}";
        Assert.Contains("until it was away and came back on 3 different days", WebUtility.HtmlDecode(await admin.GetStringAsync(url, Ct)));
        await ReturnAsync(TimeSpan.FromHours(12), TimeSpan.FromHours(11));
        Assert.Equal((3, 0), await QueryAsync(async db => (await db.AgentAbsences.CountAsync(Ct), await db.Agents.CountAsync(a => a.SilenceSeenAt != null, Ct)))); // the oldest one is gone
        var html = await admin.GetStringAsync(url, Ct);
        Assert.Contains("away 3 times in the last 60 days, for up to 13 hours", html); // a moment more than 12
        Assert.Contains("after 4 days", html);

        await QueryAsync(db => db.Agents.ExecuteUpdateAsync(a => a.SetProperty(x => x.LastContactAt, now.AddHours(-8)), Ct));
        await QueryAsync(db => db.Runs.ExecuteUpdateAsync(r => r.SetProperty(x => x.EndedAt, now.AddHours(-8)), Ct));
        foreach (var page in (string[])["/agents", "/overview", url])
        {
            html = await admin.GetStringAsync(page, Ct);
            Assert.Contains(">Away</span>", html);
            Assert.DoesNotContain(">Silent</span>", html);
        }
        await admin.SubmitAsync(url, new() { ["interval"] = "15", ["whenSilent"] = "Always" }, "?handler=Save");
        Assert.Contains("An alert, every time", await admin.GetStringAsync(url, Ct));
        Assert.Contains(">Silent</span>", await admin.GetStringAsync("/overview", Ct));
        await admin.SubmitAsync(url, new() { ["interval"] = "15", ["whenSilent"] = "9" }, "?handler=Save");
        Assert.Equal(SilenceRule.Always, await QueryAsync(db => db.Agents.Select(a => a.WhenSilent).SingleAsync(Ct)));
    }

    [Fact]
    public async Task What_is_known_of_earlier_reports_counts_from_the_start()
    {
        await _app.ReadyAsync();
        var (start, desk, lab) = (DateTimeOffset.UtcNow.AddDays(-5), new Source { Kind = SourceKind.Agent, Name = "desk" }, new Source { Kind = SourceKind.Proxmox, Name = "lab" });
        CollectionRun At(Source source, double hours) => new() { SourceId = source.Id, StartedAt = start.AddHours(hours), EndedAt = start.AddHours(hours) };
        await QueryAsync(async db => { await db.Database.MigrateAsync("20261229220351_PowerOrders", Ct); return 0; });
        await QueryAsync(async db =>
        {
            db.Sources.AddRange(desk, lab);
            await db.SaveChangesAsync(Ct);
            await db.Database.ExecuteSqlAsync($"""INSERT INTO "Agents" ("SourceId", "CredentialHash", "Version", "System", "EnrolledAt", "LastContactAt", "Networks", "ScanNetworks") VALUES ({desk.Id}, 'x', '', '', now(), now(), ARRAY[]::text[], ARRAY[]::text[])""", Ct);
            // Away with Nexus there, a short break, and a gap in which Nexus heard nobody until it was back itself.
            db.Runs.AddRange(At(desk, 0), At(desk, 10), At(desk, 10.75), At(desk, 30), At(lab, 0), At(lab, 5), At(lab, 10.5), At(lab, 29.9));
            await db.SaveChangesAsync(Ct);
            await db.Database.MigrateAsync(Ct);
            return 0;
        });
        var absence = Assert.Single(await QueryAsync(db => db.AgentAbsences.ToListAsync(Ct)));
        Assert.Equal((desk.Id, 10), (absence.SourceId, Math.Round((absence.Until - absence.From).TotalHours, 3)));
    }

    [Fact]
    public async Task A_token_works_once_and_not_for_long()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var token = await InviteAsync(admin);
        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => EnrolAsync(token)));
        Assert.Equal((1, 4), (answers.Count(a => a.StatusCode == HttpStatusCode.OK), answers.Count(a => a.StatusCode == HttpStatusCode.Unauthorized)));

        var late = await InviteAsync(admin);
        await QueryAsync(db => db.Invitations.ExecuteUpdateAsync(i => i.SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)), Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, (await EnrolAsync(late)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await EnrolAsync("guess")).StatusCode);

        // Neither the token nor the credential is in the database.
        var credential = await EnrolledAsync(admin);
        Assert.DoesNotContain(credential, await QueryAsync(db => db.Agents.Select(a => a.CredentialHash).ToListAsync(Ct)));
        foreach (var wrong in new[] { null, "", "guess", AgentSecret.Hash(credential) })
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(wrong, JsonContent.Create(Machine(), ProtocolJson.Default.AgentReport))).StatusCode);
    }

    [Fact]
    public async Task Nonsense_from_an_agent_does_no_harm()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var credential = await EnrolledAsync(admin);
        foreach (var body in new[] { "", "null", "{", "[]", "{\"host\":5}", "{\"seen\":null}" })
            Assert.InRange((int)(await SendAsync(credential, new StringContent(body, Encoding.UTF8, "application/json"))).StatusCode, 400, 499);
        Assert.InRange((int)(await SendAsync(credential, new StringContent(new string(' ', AgentProtocol.MaxReportBytes + 1), Encoding.UTF8, "application/json"))).StatusCode, 400, 499);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(credential, new StringContent("""{"networks":[null],"problems":[null],"seen":[null],"host":{"disks":[null],"interfaces":[null,{"name":"x","addresses":[null],"neighbours":[null]}]}}""", Encoding.UTF8, "application/json"))).StatusCode);

        await ReportAsync(credential, new()
        {
            Version = new('x', 5000), Host = new() { Name = "a\0b\n<script>\ud800", Form = (HostForm)77, Interfaces = [.. Enumerable.Range(0, 1000).Select(i => new InterfaceReport($"e{i}") { Mac = "nonsense", Addresses = ["x", "192.0.2.1"] })] },
            Seen = [new("00:00:5e:00:53:20", "192.0.2.20"), new("ff:ff:ff:ff:ff:ff", "192.0.2.21")], // it was not told to scan
        });
        var device = await QueryAsync(db => db.Devices.AsNoTracking().Include(d => d.Interfaces).SingleAsync(Ct));
        Assert.Equal(("ab<script>\uFFFD", DeviceKind.Other, 256), (device.Name, device.Kind, device.Interfaces.Count));
        Assert.Contains("ab&lt;script&gt;", await admin.GetStringAsync($"/devices/{device.Id}", Ct));

        // Too soon after the last one.
        using var again = new HttpRequestMessage(HttpMethod.Post, AgentProtocol.ReportPath) { Content = JsonContent.Create(Machine(), ProtocolJson.Default.AgentReport) };
        again.Headers.Authorization = new("Bearer", credential);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _app.Browser().SendAsync(again, Ct)).StatusCode);
    }

    [Fact]
    public async Task An_admin_chooses_what_is_scanned()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var credential = await EnrolledAsync(admin);
        Assert.Empty((await ReportAsync(credential, Machine())).ScanNetworks);
        var agent = await QueryAsync(db => db.Agents.AsNoTracking().SingleAsync(Ct));
        Assert.Equal(["192.0.2.0/24"], agent.Networks); // the others are too large, or not a network
        var url = $"/agents/{agent.SourceId}";

        Assert.Contains("not in one of these networks", await (await admin.SubmitAsync(url, new() { ["networks"] = "198.51.100.0/24", ["interval"] = "15" }, "?handler=Save")).TextAsync());
        Assert.Contains("from 5 to 1440", await (await admin.SubmitAsync(url, new() { ["interval"] = "1" }, "?handler=Save")).TextAsync());
        await admin.SubmitAsync(url, new() { ["networks"] = "192.0.2.0/24", ["interval"] = "30" }, "?handler=Save");

        var seen = Machine() with { Seen = [new("00:00:5e:00:53:20", "192.0.2.20"), new("00:00:5e:00:53:21", "198.51.100.1"), new("00:00:5e:00:53:10", "192.0.2.10")] };
        var answer = await ReportAsync(credential, seen);
        Assert.Equal((30, "192.0.2.0/24"), (answer.IntervalMinutes, Assert.Single(answer.ScanNetworks)));
        Assert.Equal(2, await QueryAsync(db => db.Devices.CountAsync(Ct))); // the machine, and what it found in the network it was given

        // No longer looking is not the same as gone.
        await admin.SubmitAsync(url, new() { ["interval"] = "30" }, "?handler=Save");
        await ReportAsync(credential, Machine());
        Assert.Equal((2, 0), await QueryAsync(async db => (await db.Devices.CountAsync(d => d.Status == DeviceStatus.Active, Ct), await db.Records.CountAsync(r => r.MissingSince != null, Ct))));

        await QueryAsync(db => db.Agents.ExecuteUpdateAsync(a => a.SetProperty(x => x.LastContactAt, x => x.LastContactAt.AddHours(-2)), Ct));
        Assert.Contains("Silent", await admin.GetStringAsync("/agents", Ct));

        var @operator = await _app.SignedInAsync(Role.Operator);
        Assert.DoesNotContain("handler=Save", await @operator.GetStringAsync(url, Ct));
        foreach (var (page, handler) in new[] { ("/agents", "Invite"), (url, "Save"), (url, "Delete") })
        {
            var token = Regex.Match(await @operator.GetStringAsync("/account/password", Ct), "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
            Assert.Equal("/access-denied", (await @operator.PostAsync($"{page}?handler={handler}", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token, ["interval"] = "15" }), Ct)).Headers.Location?.AbsolutePath);
        }
    }
}
