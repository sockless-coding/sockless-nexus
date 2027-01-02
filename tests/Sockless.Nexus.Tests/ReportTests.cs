using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Reports;
using Sockless.Nexus.Integrations.Notifications;

namespace Sockless.Nexus.Tests;

/// <summary>What is in a report, who may have one, and when Nexus makes one by itself.</summary>
public sealed class ReportTests : IAsyncDisposable
{
    /// <summary>Takes the place of the network, so that no message leaves this machine.</summary>
    private sealed class Receiver : HttpMessageHandler
    {
        public List<string> Messages { get; } = [];
        public HttpStatusCode Answer { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Messages.Add(await request.Content!.ReadAsStringAsync(ct));
            return new(Answer);
        }

        protected override void Dispose(bool disposing) { } // used for every message
    }

    private readonly Receiver _receiver = new();
    private readonly NexusApp _app;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static DateTimeOffset Utc(int year, int month, int day, int hour = 0) => new(year, month, day, hour, 0, 0, TimeSpan.Zero);

    public ReportTests(PostgresFixture postgres) =>
        _app = new(postgres.NewDatabase(), services: services => services.AddHttpClient<Notifier>().ConfigurePrimaryHttpMessageHandler(() => _receiver));

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private Task AddAsync(params object[] all) => QueryAsync(db =>
    {
        db.AddRange(all);
        return db.SaveChangesAsync(Ct);
    });

    private async Task<Report> MakeAsync(DateTimeOffset from, DateTimeOffset to)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<StatusReport>().MakeAsync(from, to, DateTimeOffset.UtcNow, "test", Ct);
    }

    private Task CheckAsync(DateTimeOffset at) => _app.Services.GetRequiredService<MakeReports>().CheckAsync(at, Ct);
    private Task<List<Report>> ReportsAsync() => QueryAsync(db => db.Reports.OrderBy(r => r.MadeAt).ToListAsync(Ct));
    private static ReportSection Part(Report report, string id) => report.Sections.Single(s => s.Id == id);

    private static Device Named(string name, DeviceStatus status = DeviceStatus.Active)
    {
        var device = new Device { Status = status };
        device.Entered.Name = name;
        return device;
    }

    private AlertSettings Ntfy() => new() { WebhookFormat = WebhookFormat.Ntfy, WebhookHost = "hooks.example.com", ProtectedWebhookUrl = _app.Services.GetRequiredService<SecretVault>().ProtectText("https://hooks.example.com/secret-part") };

    [Fact]
    public async Task It_has_what_happened_in_the_period_and_how_it_is_now()
    {
        await _app.ReadyAsync();
        var (from, to) = (DateTimeOffset.UtcNow.AddDays(-7), DateTimeOffset.UtcNow);
        var (gone, fresh, retired) = (Named("nas-1", DeviceStatus.Missing), Named("printer-1"), Named("old-1", DeviceStatus.Retired));
        var agent = new Source { Name = "web-1", Kind = SourceKind.Agent, Address = "", Enabled = true };
        var quiet = new Source { Name = "db-1", Kind = SourceKind.Agent, Address = "", Enabled = true };
        await AddAsync(gone, fresh, retired, agent, quiet);
        await AddAsync(
            new SourceRecord { SourceId = agent.Id, Key = "nas", DeviceId = gone.Id, FirstSeenAt = from, LastSeenAt = Utc(2026, 11, 5, 4) },
            new MachineSoftware { SourceId = agent.Id, ReadAt = to }, new MachineSoftware { SourceId = quiet.Id, ReadAt = to },
            new SoftwareItem { SourceId = agent.Id, ItemId = "openssl", Name = "openssl", Available = "3.1", IsSecurity = true },
            new SoftwareItem { SourceId = agent.Id, ItemId = "curl", Name = "curl", Available = "8.1" },
            new SoftwareItem { SourceId = quiet.Id, ItemId = "curl", Name = "curl" },
            new HistoryEvent { At = from.AddDays(1), Kind = EventKind.Found, DeviceId = fresh.Id, Subject = "printer-1", Text = "Seen for the first time, by Lab" },
            new HistoryEvent { At = from.AddDays(2), Kind = EventKind.Changed, Subject = "sw-1", Text = "Turn off port 7, by admin: applied" },
            new HistoryEvent { At = from.AddDays(3), Kind = EventKind.Problem, Text = "Lab can't be read" },
            new HistoryEvent { At = from.AddMinutes(-1), Kind = EventKind.Changed, Subject = "too-early", Text = "x" },
            new HistoryEvent { At = to, Kind = EventKind.Changed, Subject = "too-late", Text = "x" },
            new Alert { Key = "Source:1", Kind = AlertKind.Source, SubjectId = agent.Id, Title = "Lab can't be read", FirstSeen = from, OpenedAt = from },
            new Alert { Key = "Ups:1", Kind = AlertKind.Ups, Title = "Not yet a problem", FirstSeen = to },
            new Alert { Key = "MissingDevice:1", Kind = AlertKind.MissingDevice, SubjectId = gone.Id, Title = "nas-1 is missing", FirstSeen = from, OpenedAt = from },
            new Alert { Key = "EndOfSupport:1", Kind = AlertKind.EndOfSupport, SubjectId = agent.Id, Title = "The support of web-1 ends soon", FirstSeen = from, OpenedAt = from });

        var report = await MakeAsync(from, to);

        Assert.Equal(["Lab can't be read"], Part(report, "problems").Rows.Select(r => r.Subject)); // what has a section of its own isn't here too
        var missing = Assert.Single(Part(report, "missing").Rows);
        Assert.Equal(("nas-1", gone.Id, Utc(2026, 11, 5, 4)), (missing.Subject, missing.DeviceId, missing.At));
        var updates = Assert.Single(Part(report, "updates").Rows);
        Assert.Equal(("web-1", "2 updates, 1 for security."), (updates.Subject, updates.Text));
        Assert.Equal(1, Part(report, "updates").Count);
        Assert.Equal(["The support of web-1 ends soon"], Part(report, "support").Rows.Select(r => r.Subject));
        Assert.Equal(["printer-1"], Part(report, "new").Rows.Select(r => r.Subject));
        Assert.Equal(["sw-1"], Part(report, "changes").Rows.Select(r => r.Subject));
        Assert.Null(Part(report, "backups").Count); // no backup server, which isn't the same as no old backups
        Assert.Equal(("Lab can't be read", ""), Part(report, "alerts").Rows.Select(r => (r.Subject, r.Text)).Single());
    }

    [Fact]
    public async Task Updates_that_nobody_can_tell_are_listed_but_not_counted()
    {
        await _app.ReadyAsync();
        var (known, unknown) = (Named("pve-1"), Named("pve-2"));
        var source = new Source { Name = "Lab", Kind = SourceKind.Proxmox, Address = "https://192.0.2.1/", Enabled = true };
        await AddAsync(known, unknown, source);
        await AddAsync(
            new SourceRecord { SourceId = source.Id, Key = "a", DeviceId = known.Id, LastSeenAt = DateTimeOffset.UtcNow, Facts = new("a") { Updates = new(UpdateAnswer.Known, [new("curl", "1", "2")]) } },
            new SourceRecord { SourceId = source.Id, Key = "b", DeviceId = unknown.Id, LastSeenAt = DateTimeOffset.UtcNow, Facts = new("b") { Updates = new(UpdateAnswer.NotTold, []) { Reason = "It needs a newer version." } } });

        var part = Part(await MakeAsync(DateTimeOffset.UtcNow.AddDays(-7), DateTimeOffset.UtcNow), "updates");

        Assert.Equal(1, part.Count);
        Assert.Equal([("pve-1", "1 update. To install on the device itself."), ("pve-2", "Not known. It needs a newer version.")], part.Rows.Select(r => (r.Subject, r.Text)));
    }

    [Fact]
    public async Task A_long_list_is_cut_off_and_says_so()
    {
        await _app.ReadyAsync();
        var now = DateTimeOffset.UtcNow;
        await AddAsync([.. Enumerable.Range(0, 130).Select(i => new HistoryEvent { At = now.AddMinutes(-i - 1), Kind = EventKind.Renamed, Subject = $"host-{i}", Text = "x" })]);
        var part = Part(await MakeAsync(now.AddDays(-1), now), "other");
        Assert.Equal((130, 100, 30, "host-0"), (part.Count, part.Rows.Count, part.Left, part.Rows[0].Subject));
    }

    [Fact]
    public async Task An_old_report_keeps_its_figures_and_loses_links_to_what_was_deleted()
    {
        var @operator = await _app.SignedInAsync(Role.Operator, "olivia");
        var device = Named("<b>nas-1</b>", DeviceStatus.Missing);
        await AddAsync(device);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var made = await @operator.SubmitAsync("/reports/new", new() { ["Input.From"] = $"{today.AddDays(-6):yyyy-MM-dd}", ["Input.To"] = $"{today:yyyy-MM-dd}" });
        var url = made.Headers.Location!.ToString();
        Assert.Matches("^/reports/[0-9a-f-]{36}$", url);

        var html = await @operator.GetStringAsync(url, Ct);
        Assert.Contains($"<a href=\"/devices/{device.Id}\">&lt;b&gt;nas-1&lt;/b&gt;</a>", html); // devices choose their own names
        Assert.Contains("Made by olivia", html);
        Assert.Contains("<strong>Not known</strong>", html);
        Assert.Contains("data-print", html);
        Assert.Contains($"Status from {today.AddDays(-6):yyyy-MM-dd} to {today:yyyy-MM-dd}", await @operator.GetStringAsync("/reports", Ct));

        await QueryAsync(db => db.Devices.ExecuteDeleteAsync(Ct));
        html = await @operator.GetStringAsync(url, Ct);
        Assert.Contains("&lt;b&gt;nas-1", html);
        Assert.DoesNotContain("/devices/" + device.Id, html);
        Assert.Equal("report.made", await QueryAsync(db => db.Audit.OrderByDescending(a => a.Id).Select(a => a.Action).FirstAsync(Ct)));
    }

    [Theory]
    [InlineData(-6, 1, "can&#x27;t be after today")]
    [InlineData(-1, -2, "can&#x27;t be before the first")]
    [InlineData(-400, 0, "kept for a year")]
    public async Task A_period_has_to_make_sense(int from, int to, string problem)
    {
        var @operator = await _app.SignedInAsync(Role.Operator);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var answer = await @operator.SubmitAsync("/reports/new", new() { ["Input.From"] = $"{today.AddDays(from):yyyy-MM-dd}", ["Input.To"] = $"{today.AddDays(to):yyyy-MM-dd}" });
        Assert.Contains(problem, await answer.Content.ReadAsStringAsync(Ct));
        Assert.Empty(await ReportsAsync());
    }

    [Fact]
    public async Task Viewers_cant_read_reports_and_only_admins_delete_them()
    {
        var (viewer, @operator, admin) = (await _app.SignedInAsync(Role.Viewer), await _app.SignedInAsync(Role.Operator), await _app.SignedInAsync(Role.Admin));
        var report = await MakeAsync(DateTimeOffset.UtcNow.AddDays(-7), DateTimeOffset.UtcNow);
        await AddAsync(report);
        var url = $"/reports/{report.Id}";

        Assert.Equal("/access-denied", (await viewer.GetAsync(url, Ct)).Headers.Location?.AbsolutePath);
        Assert.DoesNotContain("href=\"/reports\"", await viewer.GetStringAsync("/overview", Ct));
        Assert.DoesNotContain("Delete", await @operator.GetStringAsync(url, Ct));
        Assert.Equal("/access-denied", (await @operator.SubmitAsync("/reports/new", [], "/../" + report.Id + "?handler=Delete")).Headers.Location?.AbsolutePath);
        Assert.Single(await ReportsAsync());

        Assert.Equal("/reports", (await admin.SubmitAsync(url, [], "?handler=Delete")).Headers.Location?.ToString());
        Assert.Empty(await ReportsAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(url, Ct)).StatusCode);
    }

    [Fact]
    public async Task The_schedule_makes_each_report_once_and_sends_only_numbers()
    {
        await _app.ReadyAsync();
        await AddAsync(Ntfy(), Named("secret-name", DeviceStatus.Missing),
            new ReportSchedule { Cadence = ReportCadence.Weekly, At = new(6, 0), Send = true, Address = "https://nexus.example.com", LastDue = Utc(2026, 11, 2, 6) });

        await CheckAsync(Utc(2026, 11, 9, 5)); // a Monday, an hour early
        Assert.Empty(await ReportsAsync());
        await CheckAsync(Utc(2026, 11, 9, 6));
        await CheckAsync(Utc(2026, 11, 9, 7));
        var report = Assert.Single(await ReportsAsync());
        Assert.Equal((Utc(2026, 11, 2), Utc(2026, 11, 9), null), (report.From, report.To, report.By));
        Assert.Equal("Status from 2026-11-02 to 2026-11-08", report.Title);

        var message = Assert.Single(_receiver.Messages);
        Assert.Contains("missing devices: 1", message);
        Assert.Contains($"https://nexus.example.com/reports/{report.Id}", message);
        Assert.DoesNotContain("secret-name", message);

        await CheckAsync(Utc(2026, 11, 25, 9)); // Nexus was off for two Mondays
        Assert.Equal([Utc(2026, 11, 2), Utc(2026, 11, 16)], (await ReportsAsync()).Select(r => r.From));
    }

    [Fact]
    public async Task A_message_that_doesnt_arrive_is_tried_again_for_a_day()
    {
        await _app.ReadyAsync();
        await AddAsync(Ntfy(), new ReportSchedule { Cadence = ReportCadence.Monthly, At = new(6, 0), Send = true, Address = "https://nexus.example.com", LastDue = Utc(2026, 11, 1, 6) });
        _receiver.Answer = HttpStatusCode.InternalServerError;
        await CheckAsync(Utc(2026, 12, 1, 6));
        await CheckAsync(Utc(2026, 12, 1, 7));
        Assert.Equal(2, _receiver.Messages.Count);
        Assert.Contains("status 500", _app.Services.GetRequiredService<MakeReports>().DeliveryProblem);
        Assert.Equal(Utc(2026, 11, 1), Assert.Single(await ReportsAsync()).From);

        await CheckAsync(Utc(2026, 12, 2, 7));
        _receiver.Answer = HttpStatusCode.OK;
        await CheckAsync(Utc(2026, 12, 2, 8));
        Assert.Equal(2, _receiver.Messages.Count);
    }

    [Theory]
    [InlineData(ReportCadence.Weekly, 2026, 11, 8, 2026, 11, 2)] // a Sunday
    [InlineData(ReportCadence.Weekly, 2026, 11, 9, 2026, 11, 2)] // a Monday, before the time
    [InlineData(ReportCadence.Monthly, 2027, 1, 1, 2026, 12, 1)]
    [InlineData(ReportCadence.Monthly, 2027, 1, 2, 2027, 1, 1)]
    public void The_last_moment_that_one_was_due(ReportCadence cadence, int year, int month, int day, int dueYear, int dueMonth, int dueDay) =>
        Assert.Equal(Utc(dueYear, dueMonth, dueDay, 6), new ReportSchedule { Cadence = cadence, At = new(6, 0) }.DueAt(Utc(year, month, day, 5)));

    [Fact]
    public async Task Saving_the_schedule_checks_the_address_and_makes_nothing_yet()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        Assert.Contains("value=\"https://localhost\"", await admin.GetStringAsync("/reports/schedule", Ct)); // what this browser uses
        Dictionary<string, string> fields = new() { ["Input.Cadence"] = "Weekly", ["Input.At"] = "07:30", ["Input.Send"] = "true" };
        foreach (var wrong in (string[])["", "nexus", "javascript:alert(1)", "https://user:pw@nexus.example.com", "https://nexus.example.com/reports"])
            Assert.Contains("Input_Address-error", await (await admin.SubmitAsync("/reports/schedule", new(fields) { ["Input.Address"] = wrong })).Content.ReadAsStringAsync(Ct));
        Assert.False(await QueryAsync(db => db.ReportSchedules.AnyAsync(Ct)));

        var saved = await admin.SubmitAsync("/reports/schedule", new(fields) { ["Input.Address"] = "https://nexus.example.com/" });
        Assert.Equal("/reports", saved.Headers.Location?.ToString());
        var schedule = await QueryAsync(db => db.ReportSchedules.SingleAsync(Ct));
        Assert.Equal((ReportCadence.Weekly, new TimeOnly(7, 30), true, "https://nexus.example.com"), (schedule.Cadence, schedule.At, schedule.Send, schedule.Address));
        await CheckAsync(DateTimeOffset.UtcNow);
        Assert.Empty(await ReportsAsync());
    }

    private async Task<T> UseAsync<TMaker, T>(Func<TMaker, Task<T>> make) where TMaker : notnull
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await make(scope.ServiceProvider.GetRequiredService<TMaker>());
    }

    [Fact]
    public async Task Risks_put_what_is_reachable_next_to_its_vulnerabilities()
    {
        await _app.ReadyAsync();
        var (web, db1) = (Named("web-1"), Named("db-1"));
        web.Interfaces.Add(new() { DeviceId = web.Id, Name = "eth0", Addresses = { new() { Ip = IPAddress.Parse("192.0.2.10") } } });
        db1.ParentId = web.Id;
        var gate = new Source { Name = "Gate", Kind = SourceKind.Gate, Address = "https://192.0.2.1/", Enabled = true };
        var (agent, unknown) = (new Source { Name = "web-1", Kind = SourceKind.Agent, Address = "", Enabled = true }, new Source { Name = "odd-1", Kind = SourceKind.Agent, Address = "", Enabled = true });
        var now = DateTimeOffset.UtcNow;
        await AddAsync(web, gate, agent, unknown);
        await AddAsync(db1,
            new SourceRecord { SourceId = agent.Id, Key = "host", DeviceId = web.Id, LastSeenAt = now, Facts = new("host") },
            new MachineSoftware { SourceId = agent.Id, System = "debian", Release = "bookworm", ReadAt = now }, new MachineSoftware { SourceId = unknown.Id, System = "other", ReadAt = now },
            new VulnerabilityFeed { Name = "debian:bookworm", ReadAt = now, TriedAt = now },
            new Finding { SourceId = agent.Id, Cve = "CVE-2026-0001", Package = "openssl", Fixed = "2", Severity = Severity.High, IsExploited = true },
            new Finding { SourceId = agent.Id, Cve = "CVE-2026-0002", Package = "curl", Fixed = "2", Severity = Severity.Critical },
            new Finding { SourceId = agent.Id, Cve = "CVE-2026-0003", Package = "curl", Severity = Severity.Critical }, // nothing to install yet
            new Site { SourceId = gate.Id, Key = "1", Facts = new("1") { IsEnabled = true, Hostnames = ["safe.example.com"], Backend = "http://192.0.2.10:81", Access = new("Everyone", SiteAccess.Public, null), SignIn = "Login" } },
            new Site { SourceId = gate.Id, Key = "2", Facts = new("2") { IsEnabled = true, Hostnames = ["www.example.com"], Backend = "http://192.0.2.10:80", Access = new("Everyone", SiteAccess.Public, null) } },
            new Site { SourceId = gate.Id, Key = "3", Facts = new("3") { IsEnabled = true, Hostnames = ["home.example.com"], Backend = "http://192.0.2.10:82", Access = new("LAN only", SiteAccess.LanOnly, null) } },
            new Site { SourceId = gate.Id, Key = "4", Facts = new("4") { Hostnames = ["off.example.com"], Backend = "http://192.0.2.10:83", Access = new("Everyone", SiteAccess.Public, null) } });

        // The lists are off in tests, so that nothing asks the internet.
        var report = await UseAsync<IServiceProvider, Report>(s => ActivatorUtilities.CreateInstance<RiskReport>(s, Microsoft.Extensions.Options.Options.Create(new NexusOptions())).MakeAsync(now, "test", Ct));

        Assert.Equal($"Risks on {now:yyyy-MM-dd}", report.Title);
        var exposed = Part(report, "exposed").Rows;
        Assert.Equal(["www.example.com", "safe.example.com"], exposed.Select(r => r.Subject));
        Assert.Equal("Who gets in: Everyone, without a sign-in in front. Leads to web-1. web-1 has 2 known vulnerabilities, 1 used in attacks.", exposed[0].Text);
        var machine = Assert.Single(Part(report, "vulnerabilities").Rows);
        Assert.Equal(("web-1", "2 that an update solves, of which 1 used in attacks, 1 critical, 1 high. Look at CVE-2026-0001 in openssl first."), (machine.Subject, machine.Text));
        Assert.Contains("odd-1", Part(report, "vulnerabilities").Note);
        Assert.Null(Part(report, "images").Count);
        Assert.Null(Part(report, "backups").Count);
        var weak = Assert.Single(Part(report, "weak").Rows);
        Assert.Equal(("web-1", $"/devices/{web.Id}/outage"), (weak.Subject, weak.Link));
        Assert.StartsWith("Goes off with it: db-1.", weak.Text);
    }

    [Fact]
    public async Task Risks_that_nobody_can_tell_are_not_zero()
    {
        await _app.ReadyAsync();
        var report = await UseAsync<RiskReport, Report>(r => r.MakeAsync(DateTimeOffset.UtcNow, "test", Ct));
        Assert.Equal(["exposed", "vulnerabilities", "images", "backups"], report.Sections.Where(s => s.Count is null).Select(s => s.Id));
        Assert.All(report.Sections.Where(s => s.Count is null), s => Assert.StartsWith("Not known, because", s.Empty));
    }

    [Fact]
    public async Task The_lab_on_paper_has_what_is_needed_when_nexus_is_down()
    {
        await _app.ReadyAsync();
        var (fw, sw, pve, vm, ups) = (Named("fw"), Named("sw-1"), Named("pve-1"), Named("vm-1"), Named("ups-1"));
        (fw.Entered.Kind, sw.Entered.Kind, pve.Entered.Kind, vm.Entered.Kind, ups.Entered.Kind) = (DeviceKind.Router, DeviceKind.Switch, DeviceKind.Server, DeviceKind.VirtualMachine, DeviceKind.Ups);
        vm.ParentId = pve.Id;
        pve.Notes = "the password is under the mat";
        NetworkInterface own = new() { DeviceId = pve.Id, Name = "eno1", Addresses = { new() { Ip = IPAddress.Parse("192.0.2.20") } } }, port = new() { DeviceId = sw.Id, Name = "port 7" };
        pve.Interfaces.Add(own);
        sw.Interfaces.Add(port);
        var rack = new Rack { Name = "Rack A" };
        rack.Items.Add(new() { RackId = rack.Id, DeviceId = pve.Id, Unit = 4, Height = 2 });
        rack.Items.Add(new() { RackId = rack.Id, Label = "Shelf", Unit = 9 });
        await AddAsync(fw, sw, pve, ups, Named("old-1", DeviceStatus.Retired));
        await AddAsync(vm, rack, new Network { Name = "Servers", Prefix = IPNetwork.Parse("192.0.2.0/24"), VlanId = 20, Gateway = IPAddress.Parse("192.0.2.1") },
            new Link { DeviceId = pve.Id, InterfaceId = own.Id, UplinkId = sw.Id, UplinkInterfaceId = port.Id },
            new Cable { Kind = CableKind.Power, FromId = pve.Id, ToId = ups.Id, Socket = "3" });

        var report = await UseAsync<LabReport, Report>(r => r.MakeAsync(DateTimeOffset.UtcNow, "test", Ct));

        Assert.Equal(["vm-1", "pve-1", "fw"], Part(report, "order").Rows.Select(r => r.Text));
        Assert.Equal("192.0.2.0/24, VLAN 20, gateway 192.0.2.1", Assert.Single(Part(report, "networks").Rows).Text);
        Assert.Equal("Server, 192.0.2.20", Part(report, "devices").Rows.Single(r => r.Subject == "pve-1").Text);
        Assert.Equal("Virtual machine, runs on pve-1", Part(report, "devices").Rows.Single(r => r.Subject == "vm-1").Text);
        Assert.Equal([("Shelf", "Rack A, unit 9"), ("pve-1", "Rack A, units 4 to 5")], Part(report, "racks").Rows.Select(r => (r.Subject, r.Text)));
        Assert.Equal(("pve-1", "To sw-1, port 7. On its side: eno1."), Part(report, "wires").Rows.Select(r => (r.Subject, r.Text)).Single());
        Assert.Equal(("pve-1", "From ups-1, socket 3."), Part(report, "power").Rows.Select(r => (r.Subject, r.Text)).Single());
        Assert.DoesNotContain(report.Sections.SelectMany(s => s.Rows), r => r.Subject == "old-1" || r.Text.Contains("mat")); // notes can hold anything
    }

    [Fact]
    public async Task An_incident_is_told_in_order_with_what_was_changed_before()
    {
        await _app.ReadyAsync();
        var (gone, back) = (Named("nas-1", DeviceStatus.Missing), Named("web-1"));
        var (from, to) = (Utc(2026, 11, 5, 12), Utc(2026, 11, 5, 14));
        await AddAsync(gone, back);
        await AddAsync(
            new HistoryEvent { At = from.AddDays(-2), Kind = EventKind.Changed, Subject = "sw-0", Text = "too long ago" },
            new HistoryEvent { At = from.AddHours(-2), Kind = EventKind.Changed, Subject = "sw-1", Text = "Turn off port 7, by admin: applied" },
            new HistoryEvent { At = from.AddHours(-1), Kind = EventKind.Problem, Text = "Not a change" },
            new HistoryEvent { At = from.AddMinutes(9), Kind = EventKind.Returned, DeviceId = back.Id, Subject = "web-1", Text = "It is back" },
            new HistoryEvent { At = from.AddMinutes(5), Kind = EventKind.Missing, DeviceId = gone.Id, Subject = "nas-1", Text = "No source sees it any more" },
            new HistoryEvent { At = from.AddMinutes(4), Kind = EventKind.Missing, DeviceId = back.Id, Subject = "web-1", Text = "No source sees it any more" },
            new HistoryEvent { At = to, Kind = EventKind.Changed, Subject = "sw-2", Text = "too late" },
            new Alert { Key = "MissingDevice:1", Kind = AlertKind.MissingDevice, SubjectId = gone.Id, Title = "nas-1 is missing", FirstSeen = from.AddMinutes(5), OpenedAt = from.AddMinutes(20) },
            new Alert { Key = "MissingDevice:2", Kind = AlertKind.MissingDevice, SubjectId = back.Id, Title = "something later", FirstSeen = to, OpenedAt = to });

        var report = await UseAsync<IncidentReport, Report>(r => r.MakeAsync(from, to, DateTimeOffset.UtcNow, "test", Ct));

        Assert.Equal("What happened from 2026-11-05 12:00 to 2026-11-05 14:00", report.Title);
        Assert.Equal(["sw-1"], Part(report, "before").Rows.Select(r => r.Subject));
        Assert.Equal(["web-1", "nas-1", "web-1"], Part(report, "timeline").Rows.Select(r => r.Subject));
        Assert.Equal(["nas-1"], Part(report, "gone").Rows.Select(r => r.Subject));
        Assert.Equal(["nas-1 is missing"], Part(report, "open").Rows.Select(r => r.Subject));
        Assert.Contains("What happened: What happened, in order: 3", SummariseReport.Facts(report));
    }

    [Theory]
    [InlineData("Risks", "Reachable from the internet")]
    [InlineData("Lab", "Order to shut down")]
    [InlineData("Incident", "What happened, in order")]
    public async Task Every_kind_can_be_made_and_read_by_an_operator(string kind, string words)
    {
        var @operator = await _app.SignedInAsync(Role.Operator, "olivia");
        var at = DateTime.UtcNow;
        var made = await @operator.SubmitAsync($"/reports/new?kind={kind}", new() { ["Kind"] = kind, ["Input.Start"] = $"{at.AddHours(-2):yyyy-MM-ddTHH:mm}", ["Input.End"] = $"{at:yyyy-MM-ddTHH:mm}" });
        var html = await @operator.GetStringAsync(made.Headers.Location!.ToString(), Ct);
        Assert.Contains(words, html);
        Assert.Contains("Made by olivia", html);
        var report = Assert.Single(await ReportsAsync());
        Assert.Equal(kind, report.Kind.ToString());
        Assert.Contains(report.Title, await @operator.GetStringAsync("/reports", Ct));
    }

    [Theory]
    [InlineData(-1, -2, "after the beginning")]
    [InlineData(-200, -1, "At most 7 days")]
    [InlineData(2, 3, "be in the future")]
    [InlineData(-9600, -9599, "kept for a year")]
    public async Task The_time_of_an_incident_has_to_make_sense(int start, int end, string problem)
    {
        var @operator = await _app.SignedInAsync(Role.Operator);
        var at = DateTime.UtcNow;
        var answer = await @operator.SubmitAsync("/reports/new?kind=Incident", new() { ["Kind"] = "Incident", ["Input.Start"] = $"{at.AddHours(start):yyyy-MM-ddTHH:mm}", ["Input.End"] = $"{at.AddHours(end):yyyy-MM-ddTHH:mm}" });
        Assert.Contains(problem, await answer.Content.ReadAsStringAsync(Ct));
        Assert.Empty(await ReportsAsync());
    }

    [Fact]
    public async Task A_report_says_what_changed_since_the_last_of_its_kind()
    {
        var @operator = await _app.SignedInAsync(Role.Operator);
        var now = DateTimeOffset.UtcNow;
        Report Made(ReportKind kind, int hoursAgo, int? problems, int fresh) => new()
        {
            Kind = kind, From = now.AddDays(-7), To = now, MadeAt = now.AddHours(-hoursAgo),
            Sections = [new("problems", "Problems", true, problems, 0, "", []), new("backups", "Backups", true, null, 0, "", []), new("new", "New", false, fresh, 0, "", [])],
        };
        var (old, last) = (Made(ReportKind.Status, 30, 1, 1), Made(ReportKind.Status, 1, 4, 9));
        await AddAsync(Made(ReportKind.Status, 50, 0, 0), old, Made(ReportKind.Risks, 10, 2, 2), last);

        var html = await @operator.GetStringAsync($"/reports/{last.Id}", Ct);
        Assert.Contains($"href=\"/reports/{old.Id}\"", html);
        Assert.Contains("<small>3 more</small>", html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "<small>")); // not for what nobody can tell, and not for a period
        Assert.Contains("<small>1 more</small>", await @operator.GetStringAsync($"/reports/{old.Id}", Ct));
    }
}
