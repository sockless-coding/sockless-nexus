using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;

namespace Sockless.Nexus.Tests;

/// <summary>Sources, from the form to the devices, with a fake Proxmox behind real TLS.</summary>
public sealed class CollectionTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private readonly FakeProxmox _proxmox = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _proxmox.DisposeAsync();
    }

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private Task<List<Device>> DevicesAsync() => QueryAsync(db => db.Devices.Include(d => d.Interfaces).ThenInclude(i => i.Addresses).ToListAsync(Ct));

    /// <summary>Applies a snapshot the way the runner does.</summary>
    private async Task ApplyAsync(Guid source, Snapshot snapshot, DateTimeOffset? at = null)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        await scope.ServiceProvider.GetRequiredService<Reconciler>().ApplyAsync(await db.Sources.SingleAsync(s => s.Id == source, Ct), snapshot, at ?? DateTimeOffset.UtcNow, Ct);
        await db.SaveChangesAsync(Ct);
    }

    private static Snapshot Of(params DeviceFact[] facts)
    {
        var snapshot = new Snapshot();
        snapshot.Devices.AddRange(facts);
        return snapshot;
    }

    private async Task<Guid> SourceAsync(string name, SourceKind kind = SourceKind.Proxmox)
    {
        await _app.ReadyAsync();
        var source = new Source { Name = name, Kind = kind, Address = "https://192.0.2.1/" };
        await QueryAsync(db => { db.Sources.Add(source); return db.SaveChangesAsync(Ct); });
        return source.Id;
    }

    private static Dictionary<string, string> Form(string address, string secret = FakeProxmox.Secret) => new()
    {
        ["Input.Name"] = "Lab", ["Input.Address"] = address, ["Input.IntervalMinutes"] = "15", ["Input.Fields[token]"] = FakeProxmox.Token, ["Input.Fields[secret]"] = secret,
    };

    private async Task<string> AddProxmoxAsync(HttpClient admin)
    {
        await _proxmox.StartAsync();
        var created = await admin.SubmitAsync("/sources/new/Proxmox", Form(_proxmox.Address));
        Assert.True(created.StatusCode == HttpStatusCode.Redirect, await created.TextAsync());
        return created.Headers.Location!.ToString();
    }

    /// <summary>Starts a run and waits for its result.</summary>
    private async Task<CollectionRun> RunAsync(HttpClient browser, string url)
    {
        var before = await QueryAsync(db => db.Runs.CountAsync(Ct));
        Assert.Equal(url, (await browser.SubmitAsync(url, [], "?handler=Run")).Headers.Location?.ToString());
        for (var i = 0; i < 200; i++, await Task.Delay(50, Ct))
            if (await QueryAsync(db => db.Runs.CountAsync(Ct)) > before)
                return await QueryAsync(db => db.Runs.OrderByDescending(r => r.StartedAt).FirstAsync(Ct));
        throw new TimeoutException();
    }

    private async Task<string> ReadyProxmoxAsync(HttpClient admin)
    {
        var url = await AddProxmoxAsync(admin);
        await admin.SubmitAsync(url, new() { ["fingerprint"] = _proxmox.Fingerprint }, "?handler=Trust");
        // Turned on in the database, so that no run starts by itself between two steps of a test.
        await QueryAsync(db => db.Sources.ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, true).SetProperty(x => x.NextRunAt, DateTimeOffset.UtcNow.AddDays(1)), Ct));
        return url;
    }

    [Fact]
    public async Task A_source_is_set_up_tested_trusted_and_turned_on()
    {
        _proxmox.Guests.Add(new(100, "web") { Ip = "192.0.2.20" });
        var admin = await _app.SignedInAsync(Role.Admin);
        var url = await AddProxmoxAsync(admin);

        // The certificate comes first: the token must not go to an unknown server.
        var html = await (await admin.SubmitAsync(url, [], "?handler=Test")).TextAsync();
        Assert.Contains(_proxmox.Fingerprint, html);
        Assert.Empty(_proxmox.Requests);

        await admin.SubmitAsync(url, new() { ["fingerprint"] = _proxmox.Fingerprint }, "?handler=Trust");
        Assert.Contains("2 devices", await (await admin.SubmitAsync(url, [], "?handler=Test")).TextAsync());
        Assert.Empty(await DevicesAsync()); // testing stores nothing

        await admin.SubmitAsync(url, [], "?handler=Enable");
        for (var i = 0; i < 200 && (await DevicesAsync()).Count == 0; i++)
            await Task.Delay(50, Ct);
        var devices = await DevicesAsync();
        var (node, web) = (devices.Single(d => d.Name == "pve1"), devices.Single(d => d.Name == "web"));
        Assert.Equal((DeviceKind.VirtualMachine, node.Id), (web.Kind, web.HostId!.Value));
        Assert.Equal("192.0.2.20", Assert.Single(Assert.Single(web.Interfaces).Addresses).Ip.ToString()); // without loopback and docker0
        Assert.Contains("web", await admin.GetStringAsync($"/devices/{node.Id}", Ct));
        Assert.Contains("What sources say", await admin.GetStringAsync($"/devices/{web.Id}", Ct));
        Assert.All(_proxmox.Requests, r => Assert.StartsWith("GET ", r));
    }

    [Fact]
    public async Task A_changed_certificate_stops_all_contact()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var url = await AddProxmoxAsync(admin);
        await admin.SubmitAsync(url, new() { ["fingerprint"] = new string('A', 64) }, "?handler=Trust");
        Assert.Contains("not the one that was accepted", await (await admin.SubmitAsync(url, [], "?handler=Test")).TextAsync());
        Assert.Empty(_proxmox.Requests);
    }

    [Fact]
    public async Task Secrets_are_not_shown_logged_or_sent_elsewhere()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var url = await AddProxmoxAsync(admin);
        Assert.DoesNotContain(FakeProxmox.Secret, await admin.GetStringAsync(url + "/edit", Ct));
        Assert.DoesNotContain(FakeProxmox.Secret, (await QueryAsync(db => db.Sources.SingleAsync(Ct))).Fields);
        Assert.DoesNotContain(await QueryAsync(db => db.Audit.ToListAsync(Ct)), a => a.After?.Contains(FakeProxmox.Secret) == true);

        // The token for changes is given whole or not at all, and collecting never gets it.
        var form = Form(_proxmox.Address, "");
        form["Input.Fields[changeToken]"] = FakeProxmox.ChangeToken;
        Assert.Contains("This is needed", await (await admin.SubmitAsync(url + "/edit", form)).TextAsync());
        form["Input.Fields[changeSecret]"] = FakeProxmox.ChangeSecret;
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync(url + "/edit", form)).StatusCode);
        var vault = _app.Services.GetRequiredService<SecretVault>();
        Assert.Equal(["changeSecret", "changeToken", "secret", "token"], vault.Reveal((await QueryAsync(db => db.Sources.SingleAsync(Ct))).Fields).Keys.Order());

        // Same address: the stored one stays. Another address: it has to be entered again.
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync(url + "/edit", Form(_proxmox.Address, ""))).StatusCode);
        Assert.Contains("Enter it again", await (await admin.SubmitAsync(url + "/edit", Form("https://192.0.2.99", ""))).TextAsync());
        Assert.Contains("not an address", await (await admin.SubmitAsync(url + "/edit", Form("http://192.0.2.99"))).TextAsync());

        await admin.SubmitAsync(url, new() { ["fingerprint"] = _proxmox.Fingerprint }, "?handler=Trust");
        await admin.SubmitAsync(url + "/edit", Form("https://192.0.2.99"));
        var moved = await QueryAsync(db => db.Sources.SingleAsync(Ct));
        Assert.Equal((null, false, "https://192.0.2.99:8006/"), (moved.Pin, moved.Enabled, moved.Address));
    }

    [Fact]
    public async Task Operators_may_only_start_runs()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var url = await ReadyProxmoxAsync(admin);
        var @operator = await _app.SignedInAsync(Role.Operator);
        foreach (var handler in (string[])["Test", "Trust", "Enable", "Disable"])
            Assert.Equal((handler, "/access-denied"), (handler, (await @operator.SubmitAsync(url, new() { ["fingerprint"] = "x" }, "?handler=" + handler)).Headers.Location?.AbsolutePath));
        Assert.Equal("/access-denied", (await @operator.GetAsync(url + "/edit", Ct)).Headers.Location?.AbsolutePath);
        Assert.Equal(RunOutcome.Complete, (await RunAsync(@operator, url)).Outcome);
    }

    [Fact]
    public async Task A_renamed_machine_stays_the_same_and_a_reused_number_does_not()
    {
        var web = new FakeGuest(100, "web");
        _proxmox.Guests.Add(web);
        var admin = await _app.SignedInAsync(Role.Admin);
        var url = await ReadyProxmoxAsync(admin);
        await RunAsync(admin, url);
        var id = (await DevicesAsync()).Single(d => d.Name == "web").Id;

        web.Name = "www";
        await RunAsync(admin, url);
        Assert.Equal(id, (await DevicesAsync()).Single(d => d.Name == "www").Id);

        _proxmox.Guests[0] = new(100, "other") { Mac = "02:00:00:00:99:99" };
        await RunAsync(admin, url);
        var devices = await DevicesAsync();
        Assert.Equal(DeviceStatus.Missing, devices.Single(d => d.Id == id).Status);
        Assert.NotEqual(id, devices.Single(d => d.Name == "other").Id);

        // Back from a backup.
        _proxmox.Guests[0] = web;
        await RunAsync(admin, url);
        Assert.Equal(DeviceStatus.Active, (await DevicesAsync()).Single(d => d.Id == id).Status);
    }

    [Theory]
    [InlineData("/cluster/resources", RunOutcome.Failed)]
    [InlineData("/qemu/101", RunOutcome.Partial)]
    public async Task Nothing_goes_missing_when_the_server_stops_during_a_run(string at, RunOutcome expected)
    {
        _proxmox.Guests.AddRange([new(100, "a"), new(101, "b"), new(102, "c")]);
        var admin = await _app.SignedInAsync(Role.Admin);
        var url = await ReadyProxmoxAsync(admin);
        await RunAsync(admin, url);
        _proxmox.FailsAt = at;
        Assert.Equal(expected, (await RunAsync(admin, url)).Outcome);
        Assert.All(await DevicesAsync(), d => Assert.Equal(DeviceStatus.Active, d.Status));
        Assert.Equal(4, await QueryAsync(db => db.Records.CountAsync(r => r.MissingSince == null, Ct)));
    }

    [Fact]
    public async Task Lost_rights_and_offline_nodes_make_a_run_incomplete()
    {
        _proxmox.Guests.Add(new(100, "a"));
        var admin = await _app.SignedInAsync(Role.Admin);
        var url = await ReadyProxmoxAsync(admin);
        await RunAsync(admin, url);

        _proxmox.Privileges.Remove("VM.Audit");
        var guests = _proxmox.Guests.ToList();
        _proxmox.Guests.Clear(); // Proxmox hides what the token may not see
        var run = await RunAsync(admin, url);
        Assert.Equal(RunOutcome.Partial, run.Outcome);
        Assert.Contains("VM.Audit", run.Message);

        _proxmox.Privileges.Add("VM.Audit");
        _proxmox.Guests.AddRange(guests);
        _proxmox.Offline.Add("pve1");
        Assert.Contains("offline", (await RunAsync(admin, url)).Message);
        Assert.All(await DevicesAsync(), d => Assert.Equal(DeviceStatus.Active, d.Status));
    }

    [Fact]
    public async Task A_wrong_token_is_explained_and_waits_longer_each_time()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var url = await ReadyProxmoxAsync(admin);
        await admin.SubmitAsync(url + "/edit", Form(_proxmox.Address, "wrong"));
        for (var i = 0; i < 200 && await QueryAsync(db => db.Runs.CountAsync(Ct)) == 0; i++)
            await Task.Delay(50, Ct); // saving makes it due, and the runner looks every 10 seconds
        var run = await RunAsync(admin, url);
        Assert.Equal(RunOutcome.Failed, run.Outcome);
        Assert.Contains("refused the sign-in", run.Message);
        var source = await QueryAsync(db => db.Sources.SingleAsync(Ct));
        Assert.True(source.Failures >= 1);
        Assert.True(source.NextRunAt > DateTimeOffset.UtcNow.AddMinutes(20));
        Assert.Equal(TimeSpan.FromHours(4), new Source { Failures = 50 }.Wait());
    }

    // ---- Reconciling ----

    private static DeviceFact Laptop => new("laptop") { IsWhole = true, Name = "laptop", SystemId = Guid.Parse("11112222-3333-4444-5555-666677778888"), Interfaces = [new("lan") { Mac = MacAddress.Parse("00:00:5e:00:53:01") }, new("wifi") { Mac = MacAddress.Parse("00:00:5e:00:53:02") }] };
    private static DeviceFact Seen(int last) => new($"mac/{last}") { Name = $"host-{last}", Interfaces = [new(null) { Mac = MacAddress.Parse($"00:00:5e:00:53:0{last}"), Addresses = [new(IPAddress.Parse($"192.0.2.{last}"), Assignment.Lease)] }] };

    [Fact]
    public async Task The_order_in_which_sources_arrive_does_not_matter()
    {
        List<string> results = [];
        foreach (var firewallFirst in (bool[])[true, false])
        {
            await QueryAsync(async db => { await _app.ReadyAsync(); await db.Devices.ExecuteDeleteAsync(Ct); return await db.Sources.ExecuteDeleteAsync(Ct); });
            var (inventory, firewall) = (await SourceAsync("inventory"), await SourceAsync("firewall"));
            (Guid, Snapshot)[] steps = [(inventory, Of(Laptop)), (firewall, Of(Seen(1), Seen(2), Seen(3)))];
            foreach (var (source, snapshot) in firewallFirst ? steps.Reverse() : steps)
                await ApplyAsync(source, snapshot);
            await ApplyAsync(inventory, Of(Laptop)); // once more, as in real life
            results.Add(string.Join("\n", (await DevicesAsync()).OrderBy(d => d.Name).Select(d => $"{d.Name}: {string.Join(", ", d.Interfaces.OrderBy(i => i.Name).Select(i => $"{i.Name} {MacAddress.Format(i.Mac!)} {string.Join(' ', i.Addresses.Select(a => $"{a.Ip} {a.Assignment}"))}"))}")));
        }
        Assert.Equal(results[0], results[1]);
        Assert.Equal("host-3: Unnamed 00:00:5e:00:53:03 192.0.2.3 Lease\nlaptop: lan 00:00:5e:00:53:01 192.0.2.1 Lease, wifi 00:00:5e:00:53:02 192.0.2.2 Lease", results[0]);
    }

    [Fact]
    public async Task What_a_person_entered_survives_every_run()
    {
        var source = await SourceAsync("inventory");
        await ApplyAsync(source, Of(Laptop));
        var browser = await _app.SignedInAsync(Role.Operator);
        var id = (await DevicesAsync()).Single().Id;
        await browser.SubmitAsync($"/devices/{id}/edit", new() { ["Input.Name"] = "Work laptop", ["Input.Notes"] = "Mine" });
        await browser.SubmitAsync($"/devices/{id}/interfaces/new", new() { ["Input.Name"] = "dock", ["Input.Addresses"] = "192.0.2.77" });

        await ApplyAsync(source, Of(Laptop with { Name = "renamed" }));
        var device = (await DevicesAsync()).Single();
        Assert.Equal(("Work laptop", "renamed", "Mine"), (device.Name, device.Discovered.Name, device.Notes));
        Assert.Equal("192.0.2.77", device.Interfaces.Single(i => i.Name == "dock").Addresses.Single().Ip.ToString());
        Assert.Contains("renamed", await browser.GetStringAsync($"/devices/{id}", Ct));
    }

    [Fact]
    public async Task Interface_rows_keep_their_id()
    {
        var source = await SourceAsync("inventory");
        await ApplyAsync(source, Of(Laptop));
        var before = (await DevicesAsync()).Single().Interfaces.Select(i => i.Id).Order().ToList();
        await ApplyAsync(source, Of(Laptop with { Interfaces = [.. Laptop.Interfaces.Select(i => i with { Name = i.Name + "0" })] }));
        Assert.Equal(before, (await DevicesAsync()).Single().Interfaces.Select(i => i.Id).Order());
    }

    [Fact]
    public async Task Interfaces_that_share_a_mac_stay_apart_and_addresses_go_to_the_right_one()
    {
        var (inventory, firewall) = (await SourceAsync("inventory"), await SourceAsync("firewall"));
        var mac = MacAddress.Parse("00:00:5e:00:53:01");
        var server = new DeviceFact("server") { IsWhole = true, Name = "server", Interfaces = [new("eth0") { Mac = mac }, new("br0") { Mac = mac, Addresses = [new(IPAddress.Parse("192.0.2.1"), Assignment.Static)] }] };
        List<Guid> before = [];
        for (var i = 0; i < 2; i++)
        {
            await ApplyAsync(inventory, Of(server));
            await ApplyAsync(firewall, Of(Seen(1)));
            var interfaces = (await DevicesAsync()).Single().Interfaces.OrderBy(x => x.Name).ToList();
            Assert.Equal(["br0", "eth0"], interfaces.Select(x => x.Name));
            Assert.Equal([1, 0], interfaces.Select(x => x.Addresses.Count));
            Assert.True(i == 0 || before.SequenceEqual(interfaces.Select(x => x.Id)));
            before = [.. interfaces.Select(x => x.Id)];
        }
    }

    [Fact]
    public async Task Phones_with_made_up_addresses_are_listed_apart()
    {
        var firewall = await SourceAsync("firewall");
        var phone = new DeviceFact("mac/x") { Name = "some-phone", Interfaces = [new(null) { Mac = MacAddress.Parse("02:00:00:00:00:01") }] };
        await ApplyAsync(firewall, Of(phone, Seen(1)));
        var browser = await _app.SignedInAsync(Role.Operator);
        var html = await browser.GetStringAsync("/devices", Ct);
        Assert.Contains("host-1", html);
        Assert.DoesNotContain("some-phone", html);
        Assert.Contains("some-phone", await browser.GetStringAsync("/devices?transient=true", Ct));
        Assert.Contains("some-phone", await browser.GetStringAsync("/devices?q=some", Ct));

        // Somebody knows whose it is: then it belongs in the list.
        var id = (await DevicesAsync()).Single(d => d.Name == "some-phone").Id;
        await browser.SubmitAsync($"/devices/{id}/edit", new() { ["Input.Name"] = "My phone" });
        await ApplyAsync(firewall, Of(phone, Seen(1)));
        Assert.Contains("My phone", await browser.GetStringAsync("/devices", Ct));
    }

    [Fact]
    public async Task An_ssh_source_shows_its_public_key_to_admins_only()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var created = await admin.SubmitAsync("/sources/new/PfSense", new() { ["Input.Name"] = "fw", ["Input.Address"] = "fw.example.com", ["Input.IntervalMinutes"] = "15", ["Input.Fields[user]"] = "nexus" });
        var url = created.Headers.Location!.ToString();
        var line = Regex.Match(WebUtility.HtmlDecode(await admin.GetStringAsync(url, Ct)), "ssh-rsa [^ ]+ sockless-nexus").Value;
        Assert.NotEmpty(line);
        await admin.SubmitAsync(url + "/edit", new() { ["Input.Name"] = "firewall", ["Input.Address"] = "fw.example.com", ["Input.IntervalMinutes"] = "5", ["Input.Fields[user]"] = "nexus" });
        Assert.Contains(line, WebUtility.HtmlDecode(await admin.GetStringAsync(url, Ct))); // saving again keeps the key
        Assert.Matches("data-copy=\"public-key\"[\\s\\S]*<pre id=\"public-key\">ssh-rsa ", await admin.GetStringAsync(url, Ct));
        Assert.DoesNotContain("ssh-rsa", await (await _app.SignedInAsync(Role.Operator)).GetStringAsync(url, Ct));
    }

    [Fact]
    public async Task A_sighting_is_only_missing_after_a_week()
    {
        var source = await SourceAsync("firewall");
        var start = DateTimeOffset.UtcNow;
        await ApplyAsync(source, Of(Seen(1)), start);
        await ApplyAsync(source, Of(), start.AddDays(1));
        await ApplyAsync(source, Of(), start.AddDays(7));
        Assert.Equal(DeviceStatus.Active, (await DevicesAsync()).Single().Status);
        await ApplyAsync(source, Of(), start.AddDays(9));
        Assert.Equal(DeviceStatus.Missing, (await DevicesAsync()).Single().Status);
        await ApplyAsync(source, Of(Seen(1)), start.AddDays(10));
        Assert.Equal(DeviceStatus.Active, (await DevicesAsync()).Single().Status);
    }

    [Fact]
    public async Task A_person_decides_what_is_unclear_and_the_rules_respect_it()
    {
        var (a, b, firewall) = (await SourceAsync("a"), await SourceAsync("b"), await SourceAsync("firewall"));
        DeviceFact With(string name) => new(name) { IsWhole = true, Name = name, SerialNumber = "SN-" + name, Interfaces = [new("eth0") { Mac = MacAddress.Parse("00:00:5e:00:53:01") }] };
        await ApplyAsync(a, Of(With("one1")));
        await ApplyAsync(b, Of(With("two2")));
        await ApplyAsync(firewall, Of(Seen(1)));
        Assert.Equal(2, (await DevicesAsync()).Count);

        var browser = await _app.SignedInAsync(Role.Operator);
        Assert.Contains("Several devices have its MAC address", await browser.GetStringAsync("/review", Ct));
        var record = await QueryAsync(db => db.Records.SingleAsync(r => r.DeviceId == null, Ct));
        var two = (await DevicesAsync()).Single(d => d.Name == "two2");
        await browser.SubmitAsync("/review", new() { ["record"] = record.Id.ToString(), ["device"] = two.Id.ToString() }, "?handler=Assign");
        await ApplyAsync(firewall, Of(Seen(1)));
        await ApplyAsync(a, Of(With("one1")));
        Assert.Equal(two.Id, (await QueryAsync(db => db.Records.SingleAsync(r => r.Id == record.Id, Ct))).DeviceId);
        Assert.Contains("Nothing to decide", await browser.GetStringAsync("/review", Ct));
    }

    [Fact]
    public async Task A_device_entered_by_hand_can_be_merged_and_split_again()
    {
        var firewall = await SourceAsync("firewall");
        var browser = await _app.SignedInAsync(Role.Operator);
        var created = (await browser.SubmitAsync("/devices/new", new() { ["Input.Name"] = "My NAS", ["Input.Notes"] = "Two disks" })).Headers.Location!.ToString();
        await browser.SubmitAsync(created + "/interfaces/new", new() { ["Input.Name"] = "eth0", ["Input.Addresses"] = "192.0.2.1" });
        await ApplyAsync(firewall, Of(Seen(1)));

        // The same address is only a hint.
        Assert.Equal(2, (await DevicesAsync()).Count);
        var html = await browser.GetStringAsync("/review", Ct);
        Assert.Contains("the address 192.0.2.1", html);
        var ids = (await DevicesAsync()).Select(d => d.Id.ToString()).ToList();
        await browser.SubmitAsync("/review", new() { ["first"] = ids[0], ["second"] = ids[1] }, "?handler=Merge");
        var merged = (await DevicesAsync()).Single();
        Assert.Equal(("My NAS", "Two disks", "host-1", 2), (merged.Name, merged.Notes, merged.Discovered.Name, merged.Interfaces.Count));

        // A second record, so that there is something to split.
        await ApplyAsync(await SourceAsync("other"), Of(Seen(1) with { Name = "elsewhere" }));
        var record = await QueryAsync(db => db.Records.SingleAsync(r => r.Key == "mac/1" && r.SourceId != firewall, Ct));
        var token = Regex.Match(await browser.GetStringAsync(created, Ct), "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
        var split = await browser.PostAsync(created + "/merge?handler=Split", new FormUrlEncodedContent(new Dictionary<string, string> { ["record"] = record.Id.ToString(), ["__RequestVerificationToken"] = token }), Ct);
        Assert.Equal(HttpStatusCode.Redirect, split.StatusCode);
        await ApplyAsync(firewall, Of(Seen(1)));
        Assert.Equal(["My NAS", "elsewhere"], (await DevicesAsync()).Select(d => d.Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Lookalikes_can_be_told_apart()
    {
        var browser = await _app.SignedInAsync(Role.Operator);
        foreach (var name in (string[])["nas", "NAS.example.com"])
            await browser.SubmitAsync("/devices/new", new() { ["Input.Name"] = name });
        Assert.Contains("the name nas", await browser.GetStringAsync("/review", Ct));
        var ids = (await DevicesAsync()).Select(d => d.Id.ToString()).ToList();
        await browser.SubmitAsync("/review", new() { ["first"] = ids[1], ["second"] = ids[0] }, "?handler=Distinct");
        Assert.Contains("Nothing to decide", await browser.GetStringAsync("/review", Ct));
    }

    [Fact]
    public async Task Deleting_a_source_keeps_its_devices()
    {
        var source = await SourceAsync("inventory");
        await ApplyAsync(source, Of(Laptop));
        var admin = await _app.SignedInAsync(Role.Admin);
        Assert.Equal("/sources", (await admin.SubmitAsync($"/sources/{source}/edit", [], "?handler=Delete")).Headers.Location?.ToString());
        Assert.Equal(("laptop", 2), ((await DevicesAsync()).Single().Name, (await DevicesAsync()).Single().Interfaces.Count));
    }

    [Fact]
    public async Task Discovered_networks_are_kept_up_to_date_until_a_person_edits_them()
    {
        var source = await SourceAsync("firewall");
        var snapshot = Of();
        snapshot.Networks.Add(new(IPNetwork.Parse("192.0.2.0/24"), "LAN") { VlanId = 20 });
        await ApplyAsync(source, snapshot);
        var network = await QueryAsync(db => db.Networks.SingleAsync(Ct));
        Assert.Equal(("LAN", 20), (network.Name, network.VlanId));

        var browser = await _app.SignedInAsync(Role.Operator);
        await browser.SubmitAsync($"/networks/{network.Id}/edit", new() { ["Input.Name"] = "Home", ["Input.Prefix"] = "192.0.2.0/24" });
        await ApplyAsync(source, snapshot);
        Assert.Equal("Home", (await QueryAsync(db => db.Networks.SingleAsync(Ct))).Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Vlans_of_a_switch_and_ranges_of_a_firewall_become_one_network(bool switchFirst)
    {
        var (firewall, junos) = (await SourceAsync("fw", SourceKind.PfSense), await SourceAsync("sw", SourceKind.Juniper));
        var ranges = Of();
        ranges.Networks.Add(new(IPNetwork.Parse("192.0.2.0/25"), "LAN") { Gateway = IPAddress.Parse("192.0.2.1") });
        ranges.Networks.Add(new(IPNetwork.Parse("192.0.2.128/25"), "IoT") { VlanId = 20, Pools = [new(IPAddress.Parse("192.0.2.150"), IPAddress.Parse("192.0.2.199"))] });
        var vlans = Of(new DeviceFact("chassis/1") { IsWhole = true, Name = "sw", Kind = DeviceKind.Switch, Vlans = [new(10, "main"), new(20, "things"), new(30, "guests")] });
        vlans.Networks.Add(new(IPNetwork.Parse("192.0.2.0/25"), "main") { VlanId = 10 }); // the switch has an address in it
        var steps = new[] { (firewall, ranges), (junos, vlans) };
        foreach (var (source, snapshot) in switchFirst ? steps.Reverse().Concat(steps) : steps.Concat(steps))
            await ApplyAsync(source, snapshot);

        var networks = (await QueryAsync(db => db.Networks.ToListAsync(Ct))).OrderBy(n => n.VlanId).ToList();
        Assert.Equal([$"10 {(switchFirst ? "main" : "LAN")} 192.0.2.0/25 192.0.2.1", "20 IoT 192.0.2.128/25 ", "30 guests  "], networks.Select(n => $"{n.VlanId} {n.Name} {n.Prefix} {n.Gateway}"));
        Assert.Equal("192.0.2.150 – 192.0.2.199", (await QueryAsync(db => db.Ranges.SingleAsync(Ct))).Text);

        // A pool follows its source, and what a person set apart does not.
        await QueryAsync(db => { db.Ranges.Add(new() { NetworkId = networks[1].Id, First = IPAddress.Parse("192.0.2.160"), Last = IPAddress.Parse("192.0.2.160") }); return db.SaveChangesAsync(Ct); });
        ranges.Networks[1] = ranges.Networks[1] with { Pools = [] };
        await ApplyAsync(firewall, ranges);
        Assert.Equal("192.0.2.160", (await QueryAsync(db => db.Ranges.SingleAsync(Ct))).Text);

        var html = await (await _app.SignedInAsync(Role.Viewer)).GetStringAsync("/networks", Ct);
        Assert.Contains("guests", html);
    }

    [Fact]
    public async Task A_vlan_that_a_person_entered_only_gets_its_range_from_a_source()
    {
        var (firewall, junos) = (await SourceAsync("fw", SourceKind.PfSense), await SourceAsync("sw", SourceKind.Juniper));
        await QueryAsync(db => { db.Networks.Add(new() { Name = "Mine", VlanId = 20 }); return db.SaveChangesAsync(Ct); });
        await ApplyAsync(junos, Of(new DeviceFact("chassis/1") { IsWhole = true, Vlans = [new(20, "things")] }));
        var ranges = Of();
        ranges.Networks.Add(new(IPNetwork.Parse("192.0.2.0/24"), "IoT") { VlanId = 20 });
        await ApplyAsync(firewall, ranges);
        await ApplyAsync(firewall, ranges);
        var network = await QueryAsync(db => db.Networks.SingleAsync(Ct));
        Assert.Equal(("Mine", 20, "192.0.2.0/24", (Guid?)null), (network.Name, network.VlanId, network.Prefix.ToString(), network.SourceId));
    }

    [Fact]
    public async Task What_a_switch_sees_behind_its_ports_is_taken_over_by_who_knows_it_better()
    {
        var (junos, proxmox) = (await SourceAsync("sw", SourceKind.Juniper), await SourceAsync("pve"));
        var mac = MacAddress.Parse("00:00:5e:00:53:21")!;
        await ApplyAsync(junos, Of(new DeviceFact("mac/00:00:5e:00:53:21") { Interfaces = [new(null) { Mac = mac }] }));
        Assert.Equal("00:00:5e:00:53:21", Assert.Single(await DevicesAsync()).Name);
        await ApplyAsync(proxmox, Of(new DeviceFact("qemu/100") { IsWhole = true, Name = "web", Kind = DeviceKind.VirtualMachine, Interfaces = [new("net0") { Mac = mac }] }));
        Assert.Equal("web", Assert.Single(await DevicesAsync()).Name);

        // Quiet for a while is not missing.
        await ApplyAsync(junos, Of());
        Assert.Equal(DeviceStatus.Active, Assert.Single(await DevicesAsync()).Status);
    }

    [Fact]
    public async Task A_device_page_shows_its_ports_and_what_it_is_connected_to()
    {
        var (unifi, junos) = (await SourceAsync("UniFi", SourceKind.UniFi), await SourceAsync("Switch", SourceKind.Juniper));
        var (ap, tv) = (MacAddress.Parse("00:00:5e:00:53:12"), MacAddress.Parse("00:00:5e:00:53:21"));
        await ApplyAsync(unifi, Of(
            new DeviceFact("device/ap") { IsWhole = true, Name = "ap-hall", Kind = DeviceKind.AccessPoint, Interfaces = [new("Management") { Mac = ap, Kind = InterfaceKind.Management }] },
            new DeviceFact("client/tv") { Name = "tv", UplinkKey = "device/ap", IsWireless = true, Interfaces = [new(null) { Mac = tv }] }));
        var port = new InterfaceFact("ge-0/0/0") { IsEnabled = true, IsUp = true, SpeedMbps = 1000, UntaggedVlan = 10, TaggedVlans = [30, 20], Behind = [new(ap!, 10), new(tv!, 10)] };
        await ApplyAsync(junos, Of(new DeviceFact("chassis/1") { IsWhole = true, Name = "sw-core", Kind = DeviceKind.Switch, SerialNumber = "EX0001", Vlans = [new(10, "main"), new(20, "iot")], Interfaces = [port] }));

        var devices = await DevicesAsync();
        Assert.Equal(["ap-hall", "sw-core", "tv"], devices.Select(d => d.Name).Order()); // nothing new because of the forwarding table
        var viewer = await _app.SignedInAsync(Role.Viewer);
        var page = await viewer.GetStringAsync($"/devices/{devices.Single(d => d.Name == "tv").Id}", Ct);
        Assert.Matches("<a href=\"/devices/[^\"]+\">ap-hall</a>, wireless", page);
        page = await viewer.GetStringAsync($"/devices/{devices.Single(d => d.Name == "sw-core").Id}", Ct);
        Assert.Contains("10 main", page);
        Assert.Contains("Tagged: 20 iot, 30", page);

        Assert.Matches("tv</a>, in between others|ap-hall</a>", page);

        // The port keeps its row when it changes, and loses what is no longer said.
        await ApplyAsync(junos, Of(new DeviceFact("chassis/1") { IsWhole = true, Name = "sw-core", Interfaces = [new("ge-0/0/0") { IsUp = false }] }));
        var (before, after) = (devices.Single(d => d.Name == "sw-core").Interfaces.Single(), (await DevicesAsync()).Single(d => d.Name == "sw-core").Interfaces.Single());
        Assert.Equal((before.Id, false, (int?)null, 0), (after.Id, after.IsUp, after.UntaggedVlan, after.TaggedVlans.Count));
    }

    [Fact]
    public async Task A_reservation_says_whether_something_uses_it()
    {
        var (firewall, junos) = (await SourceAsync("Firewall", SourceKind.PfSense), await SourceAsync("Switch", SourceKind.Juniper));
        await QueryAsync(db => db.Sources.ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, true).SetProperty(x => x.NextRunAt, DateTimeOffset.UtcNow.AddDays(1)), Ct));
        var now = DateTimeOffset.UtcNow;
        var (home, iot) = (IPAddress.Parse("192.0.2.10"), IPAddress.Parse("192.0.2.140"));
        static DeviceFact Reserved(string name, string mac, params AddressFact[] addresses) => new("mac/" + mac) { Name = name, Interfaces = [new(null) { Mac = MacAddress.Parse(mac), Addresses = [.. addresses] }] };
        Snapshot At(DateTimeOffset? laptop)
        {
            var snapshot = Of(new("firewall") { IsWhole = true, Name = "fw", Kind = DeviceKind.Router },
                Reserved("laptop", "00:00:5e:00:53:41", new(home, Assignment.Reservation), new(iot, Assignment.Reservation, laptop)),
                Reserved("printer", "00:00:5e:00:53:42", new AddressFact(IPAddress.Parse("192.0.2.11"), Assignment.Reservation)));
            snapshot.Networks.AddRange([new(Network.ParsePrefix("192.0.2.0/25")!.Value, "Home") { VlanId = 10 }, new(Network.ParsePrefix("192.0.2.128/25")!.Value, "IoT") { VlanId = 20 }]);
            return snapshot;
        }

        await ApplyAsync(firewall, At(now.AddHours(-1)), now.AddHours(-1));
        await ApplyAsync(firewall, At(now), now);
        var (laptop, printer) = ((await DevicesAsync()).Single(d => d.Name == "laptop").Id, (await DevicesAsync()).Single(d => d.Name == "printer").Id);
        var viewer = await _app.SignedInAsync(Role.Viewer);
        var page = await viewer.GetStringAsync($"/devices/{laptop}", Ct);
        Assert.Contains(">Online</span>", page);
        Assert.Contains("Home, VLAN 10, never seen", page);
        Assert.Contains("IoT, VLAN 20, in use now", page);
        Assert.Contains(">Never seen</span>", await viewer.GetStringAsync($"/devices/{printer}", Ct));
        Assert.Matches(@"192\.0\.2\.140\s*<div[^>]*>Also reserved: 192\.0\.2\.10<", await viewer.GetStringAsync("/devices", Ct));

        // Gone from the network, but still reserved.
        await ApplyAsync(firewall, At(null), now.AddMinutes(15));
        page = await viewer.GetStringAsync($"/devices/{laptop}", Ct);
        Assert.Contains(">Not seen now</span>", page);
        Assert.Contains($"IoT, VLAN 20, last seen {Labels.Time(now)}", page);
        Assert.DoesNotContain("Also reserved", await viewer.GetStringAsync("/devices", Ct));

        // A switch sees it, also without an address.
        await ApplyAsync(junos, Of(new DeviceFact("mac/00:00:5e:00:53:42") { Interfaces = [new(null) { Mac = MacAddress.Parse("00:00:5e:00:53:42") }] }));
        Assert.Contains(">Online</span>", await viewer.GetStringAsync($"/devices/{printer}", Ct));

        // What a source said before it stopped answering says nothing about now.
        var (records, sources, devices) = (await QueryAsync(db => db.Records.ToListAsync(Ct)), await QueryAsync(db => db.Sources.ToListAsync(Ct)), await DevicesAsync());
        Assert.False(new Sightings(records, sources, now.AddHours(3)).Of(devices.Single(d => d.Id == printer))!.IsNow);
        Assert.Null(new Sightings(records, sources, now).Of(devices.Single(d => d.Name == "fw"))); // it answers by itself
    }

    [Fact]
    public async Task What_is_behind_an_internet_port_is_no_device()
    {
        var (junos, pfSense) = (await SourceAsync("Switch", SourceKind.Juniper), await SourceAsync("Firewall", SourceKind.PfSense));
        var macs = Enumerable.Range(0x31, 4).Select(i => MacAddress.Parse($"00:00:5e:00:53:{i:x2}")!).ToList();
        static DeviceFact Seen(System.Net.NetworkInformation.PhysicalAddress mac) => new("mac/" + MacAddress.Format(mac)) { Interfaces = [new(null) { Mac = mac }] };
        DeviceFact Switch(params InterfaceFact[] ports) => new("chassis/1") { IsWhole = true, Name = "sw-core", Kind = DeviceKind.Switch, SerialNumber = "EX0001", Interfaces = [.. ports] };
        Snapshot Whole() => Of([Switch(new("ge-0/0/0") { Behind = [new(macs[0], 10)] }, new("ge-0/1/3") { Behind = [new(macs[1], 900), new(macs[2], 900), new(macs[3], 900)] }), .. macs.Select(Seen)]);
        await ApplyAsync(junos, Whole());
        var devices = await DevicesAsync();
        Assert.Equal(5, devices.Count);
        var (sw, modem) = (devices.Single(d => d.Name == "sw-core"), devices.Single(d => d.Name == MacAddress.Format(macs[3])));
        var (inside, port) = (sw.Interfaces.Single(i => i.Name == "ge-0/0/0"), sw.Interfaces.Single(i => i.Name == "ge-0/1/3"));
        await QueryAsync(async db => { (await db.Devices.SingleAsync(d => d.Id == modem.Id, Ct)).Entered.Name = "modem"; return await db.SaveChangesAsync(Ct); });

        var url = $"/devices/{sw.Id}/internet";
        Assert.Contains("denied", (await (await _app.SignedInAsync(Role.Viewer)).GetAsync(url, Ct)).Headers.Location!.ToString());
        var admin = await _app.SignedInAsync(Role.Admin);
        Assert.DoesNotContain("Only seen on", await admin.GetStringAsync(url, Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.SubmitAsync(url, new() { ["ports"] = Guid.NewGuid().ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync(url, new() { ["ports"] = port.Id.ToString() })).StatusCode);

        // What a person named stays, and what is on another port is not offered, also not to who asks for it.
        var page = await admin.GetStringAsync(url, Ct);
        Assert.Contains("these 2 devices", page);
        Assert.DoesNotContain(MacAddress.Format(macs[0]), page);
        foreach (var device in devices)
            await admin.SubmitAsync(url, new() { ["devices"] = device.Id.ToString() }, "?handler=Delete");
        string[] left = [MacAddress.Format(macs[0]), "modem", "sw-core"];
        Assert.Equal(left, (await DevicesAsync()).Select(d => d.Name).Order(StringComparer.Ordinal));

        // They don't come back, whoever sees them, and don't wait for a review either.
        await ApplyAsync(junos, Whole());
        await ApplyAsync(pfSense, Of(Seen(macs[1])));
        Assert.Equal(left, (await DevicesAsync()).Select(d => d.Name).Order(StringComparer.Ordinal));
        Assert.Equal(0, await QueryAsync(db => db.Records.CountAsync(r => r.DeviceId == null, Ct)));
        Assert.Contains(">Internet</span>", await admin.GetStringAsync($"/devices/{sw.Id}", Ct));

        // A switch that gives no ports for once doesn't undo what a person said.
        var partial = Of(Switch());
        partial.Problems.Add("Ports: no answer");
        await ApplyAsync(junos, partial);
        await ApplyAsync(junos, Whole());
        Assert.Equal((port.Id, true), (await DevicesAsync()).Single(d => d.Id == sw.Id).Interfaces.Where(i => i.Name == "ge-0/1/3").Select(i => (i.Id, i.LeadsToInternet)).Single());
        Assert.Equal(3, (await DevicesAsync()).Count);

        // Without the mark, they are devices again.
        await admin.SubmitAsync(url, []);
        await ApplyAsync(junos, Whole());
        Assert.Equal(5, (await DevicesAsync()).Count);

    }

    [Fact]
    public async Task An_optional_login_is_given_whole_or_not_at_all()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var form = new Dictionary<string, string> { ["Input.Name"] = "UniFi", ["Input.Address"] = "unifi.example.com", ["Input.IntervalMinutes"] = "15", ["Input.Fields[key]"] = "a-key" };
        var url = (await admin.SubmitAsync("/sources/new/UniFi", form)).Headers.Location!.ToString();
        Assert.Equal(["key"], await StoredAsync());
        form["Input.Fields[snmpUser]"] = "nexus";
        Assert.Contains("This is needed.", await (await admin.SubmitAsync(url + "/edit", form)).Content.ReadAsStringAsync(Ct));
        await admin.SubmitAsync(url + "/edit", new(form) { ["Input.Fields[snmpPassword]"] = "a-password" });
        Assert.Equal(["key", "snmpPassword", "snmpUser"], await StoredAsync());

        // The stored password stays, unless the address is another one.
        await admin.SubmitAsync(url + "/edit", form);
        Assert.Equal(["key", "snmpPassword", "snmpUser"], await StoredAsync());
        Assert.DoesNotContain("a-password", await admin.GetStringAsync(url + "/edit", Ct));
        Assert.Contains("only sent to the address", await (await admin.SubmitAsync(url + "/edit", new(form) { ["Input.Address"] = "other.example.com" })).Content.ReadAsStringAsync(Ct));
        form.Remove("Input.Fields[snmpUser]");
        await admin.SubmitAsync(url + "/edit", form);
        Assert.Equal(["key"], await StoredAsync());

        async Task<IEnumerable<string>> StoredAsync() => _app.Services.GetRequiredService<SecretVault>().Reveal((await QueryAsync(db => db.Sources.SingleAsync(Ct))).Fields).Keys.Order(StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_switch_without_HTTPS_needs_an_Admin_to_allow_that()
    {
        await using var fake = new FakeTpLink();
        await fake.StartAsync();
        var admin = await _app.SignedInAsync(Role.Admin);
        var form = new Dictionary<string, string> { ["Input.Name"] = "Desk", ["Input.Address"] = fake.Address, ["Input.IntervalMinutes"] = "60", ["Input.Fields[user]"] = FakeTpLink.User, ["Input.Fields[password]"] = FakeTpLink.Password };
        var url = (await admin.SubmitAsync("/sources/new/TpLink", form)).Headers.Location!.ToString();
        Assert.Contains("Nothing was sent.", await (await admin.SubmitAsync(url, [], "?handler=Test")).Content.ReadAsStringAsync(Ct));
        Assert.Empty(fake.Requests);

        form.Remove("Input.Fields[password]"); // the stored one stays
        await admin.SubmitAsync(url + "/edit", new(form) { ["Input.Fields[clear]"] = "true" });
        var page = await (await admin.SubmitAsync(url, [], "?handler=Test")).Content.ReadAsStringAsync(Ct);
        Assert.Contains("It works: 1 devices", page);
        Assert.Contains("this kind has nothing to compare", page);
        Assert.DoesNotContain("Allow changes", page);
    }

    [Fact]
    public async Task A_checkbox_of_a_source_is_stored_and_can_be_cleared()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var form = new Dictionary<string, string> { ["Input.Name"] = "Switch", ["Input.Address"] = "switch.example.com", ["Input.IntervalMinutes"] = "15", ["Input.Fields[user]"] = "nexus" };
        var url = (await admin.SubmitAsync("/sources/new/Juniper", new(form) { ["Input.Fields[oldAlgorithms]"] = "true" })).Headers.Location!.ToString();
        Assert.Contains("ssh://switch.example.com:830/", await admin.GetStringAsync(url, Ct));
        Assert.Contains("checked", await admin.GetStringAsync(url + "/edit", Ct));
        Assert.Equal(url, (await admin.SubmitAsync(url + "/edit", form)).Headers.Location?.ToString());
        Assert.DoesNotContain("checked", await admin.GetStringAsync(url + "/edit", Ct));
    }
}
