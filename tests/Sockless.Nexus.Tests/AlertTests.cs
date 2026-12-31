using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Alerts;
using Sockless.Nexus.Integrations.Notifications;

namespace Sockless.Nexus.Tests;

/// <summary>The history, what counts as a problem, and who hears about it.</summary>
public sealed class AlertTests : IAsyncDisposable
{
    /// <summary>Takes the place of the network, so that no message leaves this machine.</summary>
    private sealed class Receiver : HttpMessageHandler
    {
        public List<(string Url, string Body)> Messages { get; } = [];
        public HttpStatusCode Answer { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Messages.Add((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(ct)));
            return new(Answer);
        }

        protected override void Dispose(bool disposing) { } // used for every message
    }

    private const string Hook = "https://hooks.example.com/secret-part";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly Receiver _receiver = new();
    private readonly NexusApp _app;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public AlertTests(PostgresFixture postgres) =>
        _app = new(postgres.NewDatabase(), services: services => services.AddHttpClient<Notifier>().ConfigurePrimaryHttpMessageHandler(() => _receiver));

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private Task CheckAsync(DateTimeOffset at) => _app.Services.GetRequiredService<WatchForProblems>().CheckAsync(at, Ct);

    /// <summary>A source as the runner leaves it, with ntfy as the receiver of messages.</summary>
    private async Task<Guid> SourceAsync(SourceKind kind = SourceKind.Proxmox, string name = "Lab")
    {
        await _app.ReadyAsync();
        var source = new Source { Name = name, Kind = kind, Address = "https://192.0.2.1/", Enabled = true, NextRunAt = Now.AddDays(1) };
        await QueryAsync(async db =>
        {
            db.Sources.Add(source);
            if (!await db.AlertSettings.AnyAsync(Ct))
                db.AlertSettings.Add(new() { WebhookFormat = WebhookFormat.Ntfy, WebhookHost = "hooks.example.com", ProtectedWebhookUrl = _app.Services.GetRequiredService<SecretVault>().ProtectText(Hook) });
            return await db.SaveChangesAsync(Ct);
        });
        return source.Id;
    }

    private async Task ReadAsync(Guid source, params DeviceFact[] facts)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        var snapshot = new Snapshot();
        snapshot.Devices.AddRange(facts);
        await CollectionRunner.SaveAsync(db, scope.ServiceProvider.GetRequiredService<Reconciler>(), await db.Sources.SingleAsync(s => s.Id == source, Ct), snapshot, null, DateTimeOffset.UtcNow, Ct);
    }

    private static DeviceFact Machine(string name, int number, string? ip = null, bool whole = true) => new($"m{number}")
    {
        IsWhole = whole, Name = name,
        Interfaces = [new("eth0") { Mac = PhysicalAddress.Parse($"00005E0053{number:X2}"), MacIsAssigned = true, Addresses = ip is null ? [] : [new(IPAddress.Parse(ip), LastSeenAt: DateTimeOffset.UtcNow)] }],
    };

    private Task<List<string>> EventsAsync() => QueryAsync(db => db.Events.OrderBy(e => e.Id).Select(e => e.Subject + ": " + e.Text).ToListAsync(Ct));

    [Fact]
    public async Task A_NAS_with_a_failing_disk_or_a_full_volume_gives_an_alert()
    {
        var source = await SourceAsync(SourceKind.Qnap, "NAS");
        static StateFact Good() => new("Good", Health.Good);
        async Task SayAsync(StateFact? disk, int free, bool hasDisk = true) => await ReadAsync(source, Machine("nas-1", 1) with
        {
            Kind = DeviceKind.Storage,
            Hardware = new(null, null, null, hasDisk ? [new("Disk 1", "Example EX4000", null, 4_000_000_000_000, null) { State = disk, Temperature = 44 }] : [])
            {
                Storage = [new("Storage pool 1", null, Good()) { SizeBytes = 100, FreeBytes = 0 }, new("Volume 1", "Media", Good()) { SizeBytes = 100_000_000_000, FreeBytes = free * 1_000_000_000L, IsVolume = true }],
            },
        });
        Task<List<string>> TitlesAsync() => QueryAsync(db => db.Alerts.Where(a => a.Kind == AlertKind.Storage && a.OpenedAt != null).OrderBy(a => a.Title).Select(a => a.Title).ToListAsync(Ct));

        await SayAsync(Good(), 11);
        await CheckAsync(Now);
        Assert.Empty(await TitlesAsync()); // also not for a pool that is given out completely
        await SayAsync(new("Something new", Health.Unknown), 11);
        await CheckAsync(Now);
        Assert.Empty(await TitlesAsync());

        await SayAsync(new("Abnormal", Health.Failed), 10);
        await CheckAsync(Now);
        Assert.Equal(["Disk 1 of nas-1 has failed or is failing", "Volume 1 of nas-1 is nearly full"], await TitlesAsync());
        Assert.Contains("The NAS says: Abnormal", Assert.Single(_receiver.Messages).Body);

        var viewer = await _app.SignedInAsync(Role.Viewer);
        var html = WebUtility.HtmlDecode(await viewer.GetStringAsync($"/devices/{await QueryAsync(db => db.Devices.Select(d => d.Id).SingleAsync(Ct))}", Ct));
        Assert.Contains("badge danger\">Abnormal", html);
        Assert.Contains("44 °C", html);
        Assert.Contains("90%", html);
        Assert.Contains("Nearly full", html);

        await SayAsync(new("Abnormal", Health.Failed), 11); // a little space doesn't end it
        await CheckAsync(Now.AddMinutes(20));
        Assert.Equal(2, (await TitlesAsync()).Count);

        await SayAsync(null, 40, hasDisk: false); // taken out, which is not solved
        await CheckAsync(Now.AddMinutes(40));
        Assert.Empty(await TitlesAsync());
        Assert.Contains("Solved: Volume 1 of nas-1 is nearly full", _receiver.Messages[^1].Body);
        Assert.DoesNotContain("Disk 1", _receiver.Messages[^1].Body);
        Assert.Equal(2, _receiver.Messages.Count);
    }

    [Fact]
    public async Task The_history_starts_after_the_first_complete_run()
    {
        var lab = await SourceAsync();
        await ReadAsync(lab, Machine("web", 1, "192.0.2.10"), Machine("db", 2, "192.0.2.11"));
        Assert.Equal(["Lab: Read completely for the first time, with 2 devices"], await EventsAsync());
        Assert.Equal(0, await QueryAsync(db => db.Devices.CountAsync(d => d.NewSince != null, Ct)));

        await ReadAsync(lab, Machine("web", 1, "192.0.2.20") with { Software = "1" }, Machine("mail", 3));
        Assert.Equal(["db: No source sees it any more", "mail: Seen for the first time, by Lab", "web: Its address changed from 192.0.2.10 to 192.0.2.20"], (await EventsAsync()).Skip(1).Order(StringComparer.Ordinal));
        await ReadAsync(lab, Machine("www", 1, "192.0.2.20") with { Software = "2" }, Machine("db", 2), Machine("mail", 3));
        Assert.Equal(["db: It is back", "www: Its name changed from web to www", "www: Its software changed from 1 to 2"], (await EventsAsync()).Skip(4).Order(StringComparer.Ordinal));
        await ReadAsync(lab, Machine("www", 1, "192.0.2.20"), Machine("db", 2), Machine("mail", 3));
        Assert.Equal(7, (await EventsAsync()).Count); // what is no longer said is not an event

        var viewer = await _app.SignedInAsync(Role.Viewer);
        var id = await QueryAsync(db => db.Devices.Where(d => d.Discovered.Name == "www").Select(d => d.Id).SingleAsync(Ct));
        Assert.Contains("Its name changed", await viewer.GetStringAsync($"/devices/{id}", Ct));
        var html = await viewer.GetStringAsync($"/history?device={id}", Ct);
        Assert.Contains("Its name changed", html);
        Assert.DoesNotContain("It is back", html);
        Assert.DoesNotContain("Its name changed", await viewer.GetStringAsync("/history?kind=Missing", Ct));
        Assert.Contains("Seen for the first time", await viewer.GetStringAsync("/overview", Ct));
    }

    [Fact]
    public async Task A_new_device_gives_one_message_until_someone_knows_it()
    {
        var (lab, firewall) = (await SourceAsync(), await SourceAsync(SourceKind.PfSense, "Firewall"));
        await ReadAsync(lab, Machine("web", 1));
        await ReadAsync(firewall, Machine("web", 1, whole: false));
        await CheckAsync(Now);
        Assert.Empty(_receiver.Messages);

        await ReadAsync(firewall, Machine("web", 1, whole: false), Machine("intruder\nSubject: x", 7, "192.0.2.66", whole: false));
        await CheckAsync(Now);
        await CheckAsync(Now.AddMinutes(1));
        var (url, body) = Assert.Single(_receiver.Messages);
        Assert.Equal(Hook, url);
        Assert.Contains("Sockless Nexus: New device: intruderSubject: x\n", body);
        Assert.Contains("192.0.2.66", body);
        Assert.Contains("00:00:5e:00:53:07", body);

        // Its hypervisor names it later. It is still the same new device.
        await ReadAsync(lab, Machine("web", 1), Machine("mail", 7));
        await CheckAsync(Now.AddMinutes(2));
        Assert.Single(_receiver.Messages);
        var device = await QueryAsync(db => db.Devices.SingleAsync(d => d.NewSince != null, Ct));

        var viewer = await _app.SignedInAsync(Role.Viewer);
        Assert.DoesNotContain("I know", await viewer.GetStringAsync("/overview", Ct));
        var token = new Dictionary<string, string> { ["ids"] = device.Id.ToString() };
        Assert.Contains("/access-denied", (await viewer.SubmitAsync("/overview", token, "?handler=Known")).Headers.Location!.ToString());
        Assert.Contains("/access-denied", (await viewer.SubmitAsync($"/devices/{device.Id}", [], "?handler=Known")).Headers.Location!.ToString());

        var user = await _app.SignedInAsync(Role.Operator);
        Assert.Contains("I know it", await user.GetStringAsync("/overview", Ct));
        Assert.Equal("/overview", (await user.SubmitAsync("/overview", token, "?handler=Known")).Headers.Location!.ToString());
        Assert.DoesNotContain("I know it", await user.GetStringAsync("/overview", Ct));
        await CheckAsync(Now.AddMinutes(30));
        Assert.Single(_receiver.Messages); // they know that they know it
        Assert.Equal(0, await QueryAsync(db => db.Alerts.CountAsync(Ct)));
    }

    [Fact]
    public async Task Phones_that_make_up_an_address_are_not_announced_unless_asked()
    {
        var firewall = await SourceAsync(SourceKind.PfSense);
        await ReadAsync(firewall);
        var phone = new DeviceFact("p") { Name = "phone", Interfaces = [new((string?)null) { Mac = PhysicalAddress.Parse("02005E005301") }] };
        await ReadAsync(firewall, phone);
        await CheckAsync(Now);
        Assert.Empty(_receiver.Messages);
        Assert.Equal(1, await QueryAsync(db => db.Alerts.CountAsync(a => a.Kind == AlertKind.NewPrivateDevice, Ct)));

        await QueryAsync(async db => { (await db.AlertSettings.SingleAsync(Ct)).Muted = []; return await db.SaveChangesAsync(Ct); });
        await CheckAsync(Now.AddMinutes(1));
        Assert.Contains("New device: phone", Assert.Single(_receiver.Messages).Body);
        await CheckAsync(Now.AddDays(8)); // after a week it is no longer new
        Assert.Single(_receiver.Messages);
    }

    [Fact]
    public async Task Missing_devices_are_announced_once_and_when_they_are_back()
    {
        var lab = await SourceAsync();
        await ReadAsync(lab, Machine("web", 1), Machine("db", 2));
        await ReadAsync(lab);
        _receiver.Answer = HttpStatusCode.InternalServerError;
        await CheckAsync(Now);
        _receiver.Answer = HttpStatusCode.OK;
        await CheckAsync(Now.AddMinutes(1)); // it didn't arrive, so it is sent again
        await CheckAsync(Now.AddMinutes(2));
        Assert.Equal(2, _receiver.Messages.Count);
        Assert.Contains("2 problems", _receiver.Messages[1].Body);

        await ReadAsync(lab, Machine("web", 1));
        await QueryAsync(db => db.Devices.Where(d => d.Status == DeviceStatus.Missing).ExecuteUpdateAsync(d => d.SetProperty(x => x.Status, DeviceStatus.Retired), Ct));
        await CheckAsync(Now.AddMinutes(3));
        Assert.Equal(2, _receiver.Messages.Count); // it may go again at once
        await CheckAsync(Now.AddMinutes(20));
        Assert.Equal(3, _receiver.Messages.Count);
        Assert.Contains("Solved: web is missing", _receiver.Messages[2].Body);
        Assert.DoesNotContain("db", _receiver.Messages[2].Body); // retired by a person
    }

    [Fact]
    public async Task Sources_and_agents_that_stop_are_announced()
    {
        var (lab, agent) = (await SourceAsync(), await SourceAsync(SourceKind.Agent, "server-1"));
        await QueryAsync(async db =>
        {
            db.Agents.Add(new() { SourceId = agent, CredentialHash = "x", LastContactAt = Now });
            (await db.Sources.SingleAsync(s => s.Id == lab, Ct)).Failures = 1;
            return await db.SaveChangesAsync(Ct);
        });
        await CheckAsync(Now);
        Assert.Empty(_receiver.Messages); // one failure is often a restart

        await QueryAsync(async db =>
        {
            db.Runs.Add(new() { SourceId = lab, StartedAt = Now, EndedAt = Now, Outcome = RunOutcome.Failed, Message = "It did not answer in time." });
            (await db.Sources.SingleAsync(s => s.Id == lab, Ct)).Failures = 2;
            return await db.SaveChangesAsync(Ct);
        });
        await CheckAsync(Now.AddHours(1));
        Assert.Contains("Lab can't be read. It did not answer in time.", Assert.Single(_receiver.Messages).Body);
        await CheckAsync(Now.AddHours(1.5)); // had Nexus been off, the agent would have reported by now
        Assert.Contains("The agent on server-1 is silent", _receiver.Messages[1].Body);

        await QueryAsync(db => db.Sources.ExecuteUpdateAsync(s => s.SetProperty(x => x.Failures, 0).SetProperty(x => x.IsUntrusted, x => x.Id == lab), Ct));
        await CheckAsync(Now.AddHours(1.6));
        Assert.Contains("has another certificate or host key", _receiver.Messages[2].Body);
        Assert.Contains("Lab can't be read", string.Join("\n", await EventsAsync()));
    }

    private static AgentAbsence Away(Guid agent, double daysAgo, double hours) => new() { SourceId = agent, From = Now.AddDays(-daysAgo).AddHours(-hours), Until = Now.AddDays(-daysAgo) };

    [Fact]
    public async Task Virtual_machines_show_whether_they_are_running()
    {
        var lab = await SourceAsync();
        await ReadAsync(lab, new DeviceFact("host") { IsWhole = true, Name = "pve" }, Machine("web", 1) with { Kind = DeviceKind.VirtualMachine, IsRunning = true, ParentKey = "host" }, Machine("old-test", 2) with { Kind = DeviceKind.VirtualMachine, IsRunning = false, ParentKey = "host" });
        var viewer = await _app.SignedInAsync(Role.Viewer);
        var (running, off) = (await viewer.GetStringAsync("/virtualization?running=true", Ct), await viewer.GetStringAsync("/virtualization?running=false", Ct));
        Assert.Contains(">web</a>", running);
        Assert.DoesNotContain(">old-test</a>", running);
        Assert.Contains("Virtual machines: 2</a>", running); // the host is not one of them
        Assert.Contains(">old-test</a>", off);
        Assert.Contains("""<span class="badge ">Shut down</span>""", off);
        Assert.DoesNotContain(">web</a>", off);
        Assert.Contains("1 of 2", await viewer.GetStringAsync("/overview", Ct));
        var host = await QueryAsync(db => db.Devices.Where(d => d.Discovered.Name == "pve").Select(d => d.Id).SingleAsync(Ct));
        var html = await viewer.GetStringAsync($"/devices/{host}", Ct);
        Assert.Contains(">Running</span>", html);
        Assert.Contains(">Shut down</span>", html);

        await ReadAsync(lab, new DeviceFact("host") { IsWhole = true, Name = "pve" }, Machine("web", 1) with { IsRunning = false });
        Assert.DoesNotContain(">web</a>", await viewer.GetStringAsync("/virtualization?running=true", Ct));
        Assert.Contains("0 of 1", await viewer.GetStringAsync("/overview", Ct)); // the other one is missing now
    }

    [Fact]
    public void A_habit_takes_three_different_days()
    {
        Assert.Null(AbsencePattern.Of([Away(default, 1, 10), Away(default, 2, 10)], Now));
        Assert.Null(AbsencePattern.Of([Away(default, 1, 10), Away(default, 2, 10), Away(default, 2, 10)], Now)); // two on one day
        Assert.Null(AbsencePattern.Of([Away(default, 1, 10), Away(default, 2, 10), Away(default, 61, 10)], Now)); // too long ago
        AbsencePattern? After(double hours) => AbsencePattern.Of([Away(default, 1, 10), Away(default, 2, 14), Away(default, 3, hours)], Now);
        Assert.Equal(new(3, TimeSpan.FromHours(14), TimeSpan.FromDays(4)), After(2)); // nights, and a long weekend to come
        Assert.Equal(TimeSpan.FromDays(6), After(4 * 24)!.Limit);
        Assert.Equal(TimeSpan.FromDays(14), After(40 * 24)!.Limit);
    }

    [Fact]
    public async Task A_machine_that_comes_and_goes_gives_no_alert_until_it_stays_away_too_long()
    {
        var lab = await SourceAsync();
        var agents = new Dictionary<string, Guid>();
        foreach (var (name, kind) in new[] { ("desk", DeviceKind.Computer), ("server", DeviceKind.Server), ("watched", DeviceKind.Computer), ("ignored", DeviceKind.Server), ("fresh", DeviceKind.VirtualMachine) })
        {
            var id = agents[name] = await SourceAsync(SourceKind.Agent, name);
            var device = new Device { IsRunning = kind == DeviceKind.VirtualMachine ? false : null };
            (device.Entered.Name, device.Entered.Kind) = (name, kind);
            await QueryAsync(db =>
            {
                db.Agents.Add(new() { SourceId = id, CredentialHash = name, LastContactAt = Now, WhenSilent = name switch { "watched" => SilenceRule.Always, "ignored" => SilenceRule.Never, _ => SilenceRule.Learned } });
                db.Devices.Add(device);
                db.Records.Add(new() { SourceId = id, Key = "host", DeviceId = device.Id });
                if (name != "fresh")
                    db.AgentAbsences.AddRange(Enumerable.Range(1, 5).Select(day => Away(id, day, 10)));
                return db.SaveChangesAsync(Ct);
            });
        }

        await CheckAsync(Now.AddHours(1));
        await CheckAsync(Now.AddHours(2));
        var body = Assert.Single(_receiver.Messages).Body;
        foreach (var name in (string[])["server", "watched", "fresh"])
            Assert.Contains($"The agent on {name} is silent.", body);
        Assert.Contains("says that it is shut down", body);
        Assert.DoesNotContain("desk", body);
        Assert.DoesNotContain("ignored", body);
        Assert.Equal(5, await QueryAsync(db => db.Agents.CountAsync(a => a.SilenceSeenAt != null, Ct))); // noted for all, or it would forget

        // Saying that it is fine doesn't mean that it is back.
        await QueryAsync(db => db.Agents.Where(a => a.SourceId == agents["watched"]).ExecuteUpdateAsync(a => a.SetProperty(x => x.WhenSilent, SilenceRule.Never), Ct));
        await QueryAsync(db => db.Agents.Where(a => a.SourceId == agents["server"]).ExecuteUpdateAsync(a => a.SetProperty(x => x.LastContactAt, Now.AddHours(3)), Ct));
        await CheckAsync(Now.AddHours(3));
        Assert.Contains("Solved: The agent on server is silent", _receiver.Messages[1].Body);
        Assert.DoesNotContain("watched", _receiver.Messages[1].Body);

        await QueryAsync(db => db.Agents.Where(a => a.SourceId == agents["server"]).ExecuteUpdateAsync(a => a.SetProperty(x => x.LastContactAt, Now.AddDays(5)), Ct));
        await CheckAsync(Now.AddDays(3.9));
        Assert.Equal(2, _receiver.Messages.Count);
        await CheckAsync(Now.AddDays(4.1));
        await CheckAsync(Now.AddDays(4.2));
        Assert.Contains("The agent on desk is silent for longer than usual", _receiver.Messages[2].Body);
    }

    [Fact]
    public async Task An_address_that_two_devices_use_is_a_conflict_only_when_it_lasts()
    {
        var (lab, firewall) = (await SourceAsync(), await SourceAsync(SourceKind.PfSense, "Firewall"));
        await QueryAsync(db => { db.Networks.Add(new() { Prefix = IPNetwork.Parse("192.0.2.0/24"), Name = "Lab" }); return db.SaveChangesAsync(Ct); });
        await ReadAsync(lab, Machine("web", 1, "192.0.2.10"), Machine("inside", 4, "198.51.100.1"));
        await ReadAsync(firewall, Machine("other", 2, "192.0.2.10", whole: false), Machine("x", 5, "198.51.100.1", whole: false));
        await CheckAsync(Now);
        Assert.Empty(_receiver.Messages);
        Assert.DoesNotContain("used by", await (await _app.SignedInAsync(Role.Admin)).GetStringAsync("/overview", Ct));
        await QueryAsync(db => db.Sources.ExecuteUpdateAsync(s => s.SetProperty(x => x.IntervalMinutes, 60), Ct));
        await CheckAsync(Now.AddMinutes(46));
        var body = Assert.Single(_receiver.Messages).Body;
        Assert.Contains("192.0.2.10 is used by 2 devices. web and other.", body);
        Assert.DoesNotContain("198.51.100.1", body); // in no network that Nexus knows
    }

    [Fact]
    public async Task Changes_that_went_wrong_and_warranties_are_announced()
    {
        await SourceAsync();
        Change Made(string name, ChangeOutcome outcome) => new() { Request = new SetPortDescription("p1", "x"), Undo = null, Summary = "Describe p1", By = "admin", DeviceName = name, Outcome = outcome, EndedAt = Now, StartedAt = Now };
        var (undone, unknown, failed) = (Made("sw-1", ChangeOutcome.Undone), Made("sw-2", ChangeOutcome.Unknown), Made("sw-3", ChangeOutcome.Failed));
        await QueryAsync(db =>
        {
            db.Changes.AddRange(undone, unknown, failed);
            db.Devices.Add(new() { Entered = { Name = "nas" }, WarrantyEndsOn = DateOnly.FromDateTime(Now.UtcDateTime).AddDays(20) });
            db.Devices.Add(new() { Entered = { Name = "ups" }, WarrantyEndsOn = DateOnly.FromDateTime(Now.UtcDateTime).AddDays(90) });
            return db.SaveChangesAsync(Ct);
        });
        await CheckAsync(Now);
        var body = Assert.Single(_receiver.Messages).Body;
        Assert.Contains("A change to sw-1 was undone", body);
        Assert.Contains("Nobody knows whether a change to sw-2 was made", body);
        Assert.Contains("The warranty of nas ends", body);
        Assert.DoesNotContain("sw-3", body);
        Assert.DoesNotContain("ups", body);

        await QueryAsync(db => db.Changes.Where(c => c.Id == unknown.Id).ExecuteUpdateAsync(c => c.SetProperty(x => x.Outcome, ChangeOutcome.Applied), Ct));
        await CheckAsync(Now.AddMinutes(20));
        Assert.Contains("Solved: Nobody knows whether a change to sw-2 was made", _receiver.Messages[1].Body);
        await CheckAsync(Now.AddDays(8));
        Assert.Equal(2, _receiver.Messages.Count);
    }

    [Fact]
    public async Task Hundreds_of_problems_are_one_message()
    {
        var many = Enumerable.Range(0, 300).Select(i => new Alert { Key = $"{i}", Title = $"New device: d{i}", Kind = AlertKind.NewDevice }).ToList();
        var (title, text) = WatchForProblems.Write(many, []);
        Assert.Equal(("Sockless Nexus: 300 new devices", 21, true), (title, text.Split("\n\n").Length, text.EndsWith("And 280 more. Nexus shows all of them.")));

        // A name that a device chose doesn't become a link.
        await _app.ReadyAsync();
        await using var scope = _app.Services.CreateAsyncScope();
        var settings = new AlertSettings { WebhookFormat = WebhookFormat.Discord, ProtectedWebhookUrl = _app.Services.GetRequiredService<SecretVault>().ProtectText(Hook) };
        await scope.ServiceProvider.GetRequiredService<Notifier>().SendAsync(settings, "New device: [login](https://evil.example)", "@everyone", Ct);
        var sent = JsonDocument.Parse(Assert.Single(_receiver.Messages).Body).RootElement;
        Assert.Contains(@"\[login\]\(https://evil.example\)", sent.GetProperty("content").GetString());
        Assert.Equal(0, sent.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());
    }

    [Fact]
    public async Task Secrets_of_receivers_are_not_shown_and_not_sent_to_another_server()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        Dictionary<string, string> form = new()
        {
            ["Input.WebhookFormat"] = "Slack", ["Input.WebhookUrl"] = Hook, ["Input.WarrantyDays"] = "30", ["Input.Kinds"] = "Source", ["Input.MailPort"] = "587", ["Input.MailSecurity"] = "StartTls",
            ["Input.MailServer"] = "mail.example.com", ["Input.MailUser"] = "nexus", ["Input.MailPassword"] = "mail-secret-1", ["Input.MailFrom"] = "nexus@example.com", ["Input.MailTo"] = "you@example.com",
        };
        Assert.Equal("/alerts", (await admin.SubmitAsync("/alerts", form)).Headers.Location?.ToString());
        var html = await admin.GetStringAsync("/alerts", Ct);
        var settings = await QueryAsync(db => db.AlertSettings.SingleAsync(Ct));
        var audit = string.Concat(await QueryAsync(db => db.Audit.Select(a => a.After).ToListAsync(Ct)));
        foreach (var secret in (string[])["secret-part", "mail-secret-1"])
            Assert.DoesNotContain(secret, html + JsonSerializer.Serialize(settings) + audit);
        Assert.DoesNotContain(AlertKind.Source, settings.Muted);
        Assert.Contains(AlertKind.NewDevice, settings.Muted);

        (form["Input.MailServer"], form["Input.MailPassword"], form["Input.WebhookUrl"]) = ("other.example.com", "", "");
        Assert.Contains("Enter the password again", await (await admin.SubmitAsync("/alerts", form)).TextAsync());
        Assert.Equal("mail.example.com", (await QueryAsync(db => db.AlertSettings.SingleAsync(Ct))).MailServer);
        form["Input.MailServer"] = "";
        Assert.Equal("/alerts", (await admin.SubmitAsync("/alerts", form)).Headers.Location?.ToString());
        Assert.Equal("/alerts", (await admin.SubmitAsync("/alerts", [], "?handler=Test")).Headers.Location?.ToString());
        Assert.Equal(Hook, Assert.Single(_receiver.Messages).Url); // the saved address was kept

        Assert.Contains("/access-denied", (await (await _app.SignedInAsync(Role.Operator)).GetAsync("/alerts", Ct)).Headers.Location!.ToString());
    }

    [Fact]
    public async Task Email_is_sent_to_everyone_on_the_list()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var received = ReceiveMailAsync(listener);
        var admin = await _app.SignedInAsync(Role.Admin);
        Dictionary<string, string> form = new()
        {
            ["Input.WebhookFormat"] = "Off", ["Input.WarrantyDays"] = "30", ["Input.MailServer"] = "127.0.0.1", ["Input.MailPort"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(), ["Input.MailSecurity"] = "None",
            ["Input.MailFrom"] = "nexus@example.com", ["Input.MailTo"] = "a@example.com, b@example.com",
        };
        Assert.Equal("/alerts", (await admin.SubmitAsync("/alerts", form)).Headers.Location?.ToString());
        Assert.Equal("/alerts", (await admin.SubmitAsync("/alerts", [], "?handler=Test")).Headers.Location?.ToString());
        var mail = await received.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        foreach (var expected in (string[])["RCPT TO:<a@example.com>", "RCPT TO:<b@example.com>", "Subject: Sockless Nexus: test message", "arrive here"])
            Assert.Contains(expected, mail);
    }

    /// <summary>The least a mail server has to say.</summary>
    private static async Task<string> ReceiveMailAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync(Ct);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
        var all = new StringBuilder();
        await writer.WriteLineAsync("220 mail.example.com");
        for (var inMessage = false; await reader.ReadLineAsync(Ct) is { } line;)
        {
            all.AppendLine(line);
            if (inMessage && line != ".")
                continue;
            var starts = line == "DATA";
            await writer.WriteLineAsync(starts ? "354 go ahead" : line == "QUIT" ? "221 bye" : "250 ok");
            inMessage = starts;
            if (line == "QUIT")
                break;
        }

        return all.ToString();
    }
}
