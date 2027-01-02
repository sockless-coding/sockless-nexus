using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Networks;

namespace Sockless.Nexus.Tests;

/// <summary>Devices, networks and locations entered by hand.</summary>
public sealed class InventoryTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private async Task<Device> AddAsync(Device device)
    {
        await _app.ReadyAsync();
        await QueryAsync(db => { db.Devices.Add(device); return db.SaveChangesAsync(Ct); });
        return device;
    }

    private static Device Named(string name)
    {
        var device = new Device();
        device.Entered.Name = name;
        return device;
    }

    private static async Task<string> CreatedAsync(HttpClient browser, string url, Dictionary<string, string> fields)
    {
        var response = await browser.SubmitAsync(url, fields);
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, await response.TextAsync());
        return response.Headers.Location!.ToString();
    }

    [Fact]
    public async Task A_device_can_be_added_changed_retired_and_deleted()
    {
        var browser = await _app.SignedInAsync(Role.Operator);
        Assert.Contains("Enter a name", await (await browser.SubmitAsync("/devices/new", [])).TextAsync());

        var url = await CreatedAsync(browser, "/devices/new", new() { ["Input.Name"] = "nas-1", ["Input.Kind"] = "Storage", ["Input.Tags"] = "backup, media, Backup" });
        Assert.Equal(["backup", "media"], (await QueryAsync(db => db.Devices.SingleAsync(Ct))).Tags);

        await CreatedAsync(browser, url + "/edit", new() { ["Input.Name"] = "nas-2", ["Input.Kind"] = "Storage" });
        Assert.Contains("nas-2", await browser.GetStringAsync("/devices", Ct));

        Assert.Equal(url, (await browser.SubmitAsync(url, [], "?handler=Retire")).Headers.Location?.ToString());
        Assert.DoesNotContain("nas-2", await browser.GetStringAsync("/devices", Ct));
        Assert.Contains("nas-2", await browser.GetStringAsync("/devices?status=Retired", Ct));

        Assert.Equal("/devices", (await browser.SubmitAsync(url, [], "?handler=Delete")).Headers.Location?.ToString());
        Assert.Equal(["device.created", "device.updated", "device.retired", "device.deleted"],
            await QueryAsync(db => db.Audit.Where(a => a.Action.StartsWith("device.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct)));
    }

    [Fact]
    public async Task A_viewer_can_look_but_not_change()
    {
        var device = await AddAsync(Named("nas-1"));
        var viewer = await _app.SignedInAsync(Role.Viewer);
        var html = await viewer.GetStringAsync($"/devices/{device.Id}", Ct);
        Assert.Contains("nas-1", html);
        Assert.DoesNotContain("handler=Delete", html);

        var token = Regex.Match(await viewer.GetStringAsync("/account/password", Ct), "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
        foreach (var handler in (string[])["Retire", "Restore", "Delete"])
        {
            var response = await viewer.PostAsync($"/devices/{device.Id}?handler={handler}", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }), Ct);
            Assert.Equal((handler, "/access-denied"), (handler, response.Headers.Location?.AbsolutePath));
        }
        foreach (var url in (string[])[$"/devices/{device.Id}/edit", $"/devices/{device.Id}/interfaces/new", $"/devices/{device.Id}/ports/new", $"/devices/{device.Id}/connection", $"/networks/{Guid.NewGuid()}/edit", $"/locations/{Guid.NewGuid()}"])
            Assert.Equal((url, "/access-denied"), (url, (await viewer.GetAsync(url, Ct)).Headers.Location?.AbsolutePath));
        Assert.Equal(DeviceStatus.Active, (await QueryAsync(db => db.Devices.SingleAsync(Ct))).Status);
    }

    [Fact]
    public async Task Entered_values_win_and_discovered_ones_stay()
    {
        var device = Named("My NAS");
        (device.Discovered.Name, device.Discovered.Model) = ("nas-1", "X100");
        await AddAsync(device);
        var browser = await _app.SignedInAsync(Role.Operator);

        var html = await browser.GetStringAsync($"/devices/{device.Id}", Ct);
        Assert.Contains("My NAS", html);
        Assert.Contains("nas-1", html);

        // Emptying the field brings the discovered name back.
        await CreatedAsync(browser, $"/devices/{device.Id}/edit", new() { ["Input.Name"] = "" });
        var saved = await QueryAsync(db => db.Devices.SingleAsync(Ct));
        Assert.Equal(("nas-1", null, "X100"), (saved.Name, saved.Entered.Name, saved.Discovered.Model));
    }

    [Fact]
    public async Task Search_finds_devices_by_what_people_know_about_them()
    {
        var device = Named("nas-1");
        device.Entered.SerialNumber = "SN-77";
        device.Tags = ["backup"];
        var item = new Domain.NetworkInterface { DeviceId = device.Id, Name = "eth0", Mac = PhysicalAddress.Parse("00005E005301") };
        item.Addresses.Add(new() { InterfaceId = item.Id, Ip = IPAddress.Parse("192.0.2.10") });
        device.Interfaces.Add(item);
        await AddAsync(device);
        await AddAsync(Named("printer"));

        var browser = await _app.SignedInAsync(Role.Viewer);
        foreach (var query in (string[])["NAS", "sn-77", "backup", "192.0.2.10", "00:00:5e:00:53:01", "00-00-5E-00-53-01"])
        {
            var html = await browser.GetStringAsync("/devices?q=" + Uri.EscapeDataString(query), Ct);
            Assert.True(html.Contains($"/devices/{device.Id}"), query);
            Assert.False(html.Contains(">printer<"), query);
        }
    }

    [Fact]
    public async Task Interfaces_are_checked_and_a_mac_belongs_to_one_device()
    {
        var (first, second) = (await AddAsync(Named("nas-1")), await AddAsync(Named("nas-2")));
        var browser = await _app.SignedInAsync(Role.Operator);
        await CreatedAsync(browser, $"/devices/{first.Id}/interfaces/new", new() { ["Input.Name"] = "eth0", ["Input.Mac"] = "0000.5e00.5301", ["Input.Addresses"] = "192.0.2.10\n2001:db8::1" });

        var html = await (await browser.SubmitAsync($"/devices/{second.Id}/interfaces/new", new() { ["Input.Name"] = "eth0", ["Input.Mac"] = "00:00:5E:00:53:01", ["Input.Addresses"] = "10" })).TextAsync();
        Assert.Contains("nas-1 already has this address", html);
        Assert.Contains("\"10\" is not an IP address", html);

        var item = await QueryAsync(db => db.Interfaces.Include(i => i.Addresses).SingleAsync(Ct));
        Assert.Equal(2, item.Addresses.Count);
        var url = $"/devices/{first.Id}/interfaces/{item.Id}";
        await CreatedAsync(browser, url, new() { ["Input.Name"] = "eth0", ["Input.Addresses"] = "192.0.2.10\n192.0.2.11" });
        Assert.Equal(["192.0.2.10", "192.0.2.11"], (await QueryAsync(db => db.Addresses.ToListAsync(Ct))).Select(a => a.Ip.ToString()).Order());

        await browser.SubmitAsync(url, [], "?handler=Delete");
        Assert.Equal(0, await QueryAsync(db => db.Addresses.CountAsync(Ct)));
    }

    [Fact]
    public async Task Addresses_can_be_set_apart()
    {
        await _app.ReadyAsync();
        var network = new Network { Name = "Lab", Prefix = IPNetwork.Parse("192.0.2.0/24") };
        await QueryAsync(db => { db.Networks.Add(network); return db.SaveChangesAsync(Ct); });
        var (browser, viewer) = (await _app.SignedInAsync(Role.Operator), await _app.SignedInAsync(Role.Viewer));
        var url = $"/networks/{network.Id}/ranges/new";
        Assert.Equal("/access-denied", (await viewer.GetAsync(url, Ct)).Headers.Location?.AbsolutePath);
        Assert.DoesNotContain("ranges/new", await viewer.GetStringAsync($"/networks/{network.Id}", Ct));
        Assert.Contains("value=\"192.0.2.7\"", await browser.GetStringAsync(url + "?first=192.0.2.7", Ct));

        Assert.Contains("Enter an address in 192.0.2.0/24.", await (await browser.SubmitAsync(url, new() { ["Input.First"] = "198.51.100.1" })).TextAsync());
        Assert.Contains("comes after the first one", await (await browser.SubmitAsync(url, new() { ["Input.First"] = "192.0.2.9", ["Input.Last"] = "192.0.2.2" })).TextAsync());
        await CreatedAsync(browser, url, new() { ["Input.First"] = "192.0.2.1", ["Input.Last"] = "192.0.2.9", ["Input.Kind"] = "Reserved", ["Input.Name"] = "Printers" });
        Assert.Contains("already set apart for Printers", await (await browser.SubmitAsync(url, new() { ["Input.First"] = "192.0.2.9" })).TextAsync());
        var html = await viewer.GetStringAsync($"/networks/{network.Id}", Ct);
        Assert.Contains("Reserved: Printers, 9 not in use", html);
        Assert.Contains("0 in use of 254, 245 free", html);
        Assert.Contains("192.0.2.10</span>", html);
        Assert.Contains("0 of 254", await viewer.GetStringAsync("/networks", Ct));

        // The network can't shrink away from under it.
        Assert.Contains("would be outside", await (await browser.SubmitAsync($"/networks/{network.Id}/edit", new() { ["Input.Name"] = "Lab", ["Input.Prefix"] = "192.0.2.128/25" })).TextAsync());

        var range = await QueryAsync(db => db.Ranges.SingleAsync(Ct));
        await CreatedAsync(browser, $"/networks/{network.Id}/ranges/{range.Id}", new() { ["Input.First"] = "192.0.2.5", ["Input.Kind"] = "Reserved" });
        range = await QueryAsync(db => db.Ranges.SingleAsync(Ct));
        Assert.Equal(("192.0.2.5", null), (range.Text, range.Name));
        await browser.SubmitAsync($"/networks/{network.Id}/ranges/{range.Id}", [], "?handler=Delete");
        Assert.Equal(0, await QueryAsync(db => db.Ranges.CountAsync(Ct)));
    }

    [Fact]
    public async Task A_vlan_can_be_entered_without_a_range()
    {
        var browser = await _app.SignedInAsync(Role.Operator);
        Assert.Contains("or at least a VLAN", await (await browser.SubmitAsync("/networks/new", new() { ["Input.Name"] = "Guests" })).TextAsync());
        await CreatedAsync(browser, "/networks/new", new() { ["Input.Name"] = "Guests", ["Input.VlanId"] = "30" });
        Assert.Contains("Guests already has this VLAN", await (await browser.SubmitAsync("/networks/new", new() { ["Input.Name"] = "More", ["Input.VlanId"] = "30" })).TextAsync());
        var network = await QueryAsync(db => db.Networks.SingleAsync(Ct));
        Assert.Contains("is not known", await browser.GetStringAsync($"/networks/{network.Id}", Ct));
        Assert.Contains("Not known", await browser.GetStringAsync("/networks", Ct));
    }

    [Fact]
    public async Task Ports_of_a_switch_can_be_entered_by_hand()
    {
        var device = Named("sw-desk");
        device.Entered.Kind = DeviceKind.Switch;
        await AddAsync(device);
        await QueryAsync(db => { db.Networks.Add(new() { Name = "IoT", Prefix = IPNetwork.Parse("192.0.2.0/24"), VlanId = 20 }); return db.SaveChangesAsync(Ct); });
        var browser = await _app.SignedInAsync(Role.Operator);
        var fields = new Dictionary<string, string> { ["Input.Prefix"] = "Port", ["Input.First"] = "1", ["Input.Count"] = "10", ["Input.WithPoe"] = "4", ["Input.SpeedMbps"] = "1000", ["Input.UntaggedVlan"] = "10" };
        await CreatedAsync(browser, $"/devices/{device.Id}/ports/new", fields);
        Assert.Contains("There already is a \"Port 1\"", await (await browser.SubmitAsync($"/devices/{device.Id}/ports/new", fields)).TextAsync());

        var ports = await QueryAsync(db => db.Interfaces.ToListAsync(Ct));
        Assert.Equal((10, 4), (ports.Count, ports.Count(p => p.Poe == Poe.On)));
        var url = $"/devices/{device.Id}/interfaces/{ports.Single(p => p.Name == "Port 2").Id}";
        Assert.Contains("\"x\" is not a VLAN", await (await browser.SubmitAsync(url, new() { ["Input.Name"] = "Port 2", ["Input.TaggedVlans"] = "20, x" })).TextAsync());
        await CreatedAsync(browser, url, new() { ["Input.Name"] = "Port 2", ["Input.Description"] = "camera", ["Input.UntaggedVlan"] = "10", ["Input.TaggedVlans"] = "30,20", ["Input.IsEnabled"] = "false" });
        var html = await browser.GetStringAsync($"/devices/{device.Id}", Ct);
        Assert.Contains("Tagged: 20 IoT, 30", html);
        Assert.Contains("Turned off", html);
        Assert.True(html.IndexOf("aria-label=\"Port 2,", StringComparison.Ordinal) < html.IndexOf("aria-label=\"Port 10,", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_connection_can_be_entered_and_protected()
    {
        var (sw, nas) = (Named("sw-desk"), Named("nas-1"));
        sw.Entered.Kind = DeviceKind.Switch;
        var port = new Domain.NetworkInterface { DeviceId = sw.Id, Name = "Port 7" };
        sw.Interfaces.Add(port);
        await AddAsync(sw);
        await AddAsync(nas);
        var browser = await _app.SignedInAsync(Role.Operator);
        Assert.Contains("Choose where", await (await browser.SubmitAsync($"/devices/{nas.Id}/connection", new() { ["Uplink"] = "" })).TextAsync());
        await CreatedAsync(browser, $"/devices/{nas.Id}/connection", new() { ["Uplink"] = $"{sw.Id}/{port.Id}" });
        Assert.Matches("sw-desk</a></td>\\s*<td>Port 7</td>", await browser.GetStringAsync($"/devices/{nas.Id}", Ct));
        Assert.Contains("aria-label=\"Port 7, state not known, nas-1\"", await browser.GetStringAsync($"/devices/{sw.Id}", Ct));
        Assert.Contains("on Port 7, entered", await browser.GetStringAsync("/topology", Ct));
        Assert.Contains("aria-label=\"nas-1, other, on Port 7, entered\"", await browser.GetStringAsync("/topology", Ct));
        // One view at a time. The map is the first.
        await AddAsync(Named("lost-1"));
        foreach (var (address, shown) in ((string, string)[])[("/topology", "class=\"map\""), ("/topology?view=nonsense", "class=\"map\""), ("/topology?view=9", "class=\"map\""), ("/topology?view=tree", "class=\"topology\""), ("/topology?view=table", "<th>How it is known</th>"), ("/topology?view=unplaced", "lost-1</a>")])
        {
            var page = await browser.GetStringAsync(address, Ct);
            foreach (var part in (string[])["class=\"map\"", "class=\"topology\"", "<th>How it is known</th>", "lost-1</a>"])
                Assert.Equal((address, part, part == shown), (address, part, page.Contains(part)));
        }
        var backbone = await browser.GetStringAsync("/topology?backbone=true", Ct);
        Assert.Contains("Plugged in: 1<", backbone);
        Assert.DoesNotContain("aria-label=\"nas-1,", backbone);

        // Operators see what is protected, Admins decide.
        var admin = await _app.SignedInAsync(Role.Admin);
        Assert.Equal("/protection", (await admin.SubmitAsync("/protection", new() { ["port"] = port.Id.ToString() }, "?handler=Port")).Headers.Location?.ToString());
        Assert.Equal("/protection", (await admin.SubmitAsync("/protection", new() { ["device"] = nas.Id.ToString() }, "?handler=Nexus")).Headers.Location?.ToString());
        Assert.Contains("nas-1, protected\"", await browser.GetStringAsync($"/devices/{sw.Id}", Ct));
        Assert.Contains("Nexus runs here", await browser.GetStringAsync("/protection", Ct));
        var token = Regex.Match(await browser.GetStringAsync("/account/password", Ct), "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
        foreach (var handler in (string[])["Nexus", "Admin", "Port", "Remove"])
        {
            var id = (handler == "Port" ? port.Id : nas.Id).ToString();
            var response = await browser.PostAsync($"/protection?handler={handler}", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token, ["device"] = id, ["port"] = id, ["id"] = id }), Ct);
            Assert.Equal((handler, "/access-denied"), (handler, response.Headers.Location?.AbsolutePath));
        }

        await browser.SubmitAsync($"/devices/{nas.Id}/connection", [], "?handler=Remove");
        Assert.Equal(0, await QueryAsync(db => db.Links.CountAsync(Ct)));
    }

    [Fact]
    public async Task A_device_cannot_run_on_itself()
    {
        var host = await AddAsync(Named("host"));
        var guest = Named("guest");
        guest.ParentId = host.Id;
        await AddAsync(guest);
        var browser = await _app.SignedInAsync(Role.Operator);
        Assert.Contains("run on itself", await (await browser.SubmitAsync($"/devices/{host.Id}/edit", new() { ["Input.Name"] = "host", ["Input.ParentId"] = guest.Id.ToString() })).TextAsync());
    }

    [Fact]
    public async Task A_network_shows_who_uses_it_and_what_is_free()
    {
        var browser = await _app.SignedInAsync(Role.Operator);
        var wrong = await (await browser.SubmitAsync("/networks/new", new() { ["Input.Name"] = "x", ["Input.Prefix"] = "192.0.2.0/33" })).TextAsync();
        Assert.Contains("Enter a range such as", wrong);
        Assert.Contains("inside the range", await (await browser.SubmitAsync("/networks/new", new() { ["Input.Name"] = "x", ["Input.Prefix"] = "192.0.2.0/29", ["Input.Gateway"] = "198.51.100.1" })).TextAsync());

        // An address with a length means the range it is in.
        var url = await CreatedAsync(browser, "/networks/new", new() { ["Input.Name"] = "Lab", ["Input.Prefix"] = "192.0.2.5/29", ["Input.VlanId"] = "20", ["Input.Gateway"] = "192.0.2.1" });
        Assert.Contains("Lab already has this range", await (await browser.SubmitAsync("/networks/new", new() { ["Input.Name"] = "Again", ["Input.Prefix"] = "192.0.2.0/29" })).TextAsync());

        foreach (var (name, mac) in (ValueTuple<string, string>[])[("nas-1", "00005E005301"), ("nas-2", "00005E005302")])
        {
            var device = Named(name);
            var item = new Domain.NetworkInterface { DeviceId = device.Id, Name = "eth0", Mac = PhysicalAddress.Parse(mac) };
            item.Addresses.Add(new() { InterfaceId = item.Id, Ip = IPAddress.Parse("192.0.2.2") });
            device.Interfaces.Add(item);
            await AddAsync(device);
        }

        var html = await browser.GetStringAsync(url, Ct);
        Assert.Contains("192.0.2.0/29", html);
        Assert.Contains("1 in use of 6, 4 free", html); // 6 hosts, without the gateway and 192.0.2.2
        Assert.Contains("<span class=\"mono\">192.0.2.3</span>", html);
        Assert.Contains("Conflict", html);
        Assert.Contains("192.0.2.0/29", await browser.GetStringAsync("/networks", Ct));

        Assert.Equal("/networks", (await browser.SubmitAsync(url + "/edit", [], "?handler=Delete")).Headers.Location?.ToString());
        Assert.Equal(2, await QueryAsync(db => db.Devices.CountAsync(Ct)));
    }

    [Fact]
    public async Task Only_who_was_seen_lately_is_in_conflict_about_an_address()
    {
        var browser = await _app.SignedInAsync(Role.Operator);
        var url = await CreatedAsync(browser, "/networks/new", new() { ["Input.Name"] = "Lab", ["Input.Prefix"] = "192.0.2.0/24" });
        var source = new Source { Name = "firewall", Kind = SourceKind.PfSense, Enabled = false };
        await QueryAsync(db => { db.Sources.Add(source); return db.SaveChangesAsync(Ct); });
        var now = DateTimeOffset.UtcNow;

        // A container that was made again twice, and has another MAC address each time.
        await SeenAsync("020000000001", now.AddDays(-1));
        await SeenAsync("020000000002", now.AddMinutes(-61));
        await SeenAsync("020000000003", now);
        var html = await browser.GetStringAsync(url, Ct);
        Assert.DoesNotContain("Conflict", html);
        Assert.DoesNotContain("Used by more than one", html);
        Assert.Equal(2, html.Split(">Earlier<").Length - 1);

        // Two that take turns in the ARP table.
        await SeenAsync("020000000004", now.AddMinutes(-40));
        html = await browser.GetStringAsync(url, Ct);
        Assert.Equal(2, html.Split(">Conflict<").Length - 1);
        Assert.Equal(2, html.Split(">Earlier<").Length - 1);

        async Task SeenAsync(string mac, DateTimeOffset at)
        {
            var device = Named(mac);
            var item = new Domain.NetworkInterface { DeviceId = device.Id, SourceId = source.Id, Name = "eth0", Mac = PhysicalAddress.Parse(mac) };
            item.Addresses.Add(new() { InterfaceId = item.Id, Ip = IPAddress.Parse("192.0.2.4"), SourceId = source.Id, LastSeenAt = at });
            device.Interfaces.Add(item);
            await AddAsync(device);
        }
    }

    [Fact]
    public async Task Locations_form_a_tree()
    {
        var browser = await _app.SignedInAsync(Role.Operator);
        await CreatedAsync(browser, "/locations/new", new() { ["Input.Name"] = "Home", ["Input.Kind"] = "Site" });
        var home = (await QueryAsync(db => db.Locations.SingleAsync(Ct))).Id;
        await CreatedAsync(browser, "/locations/new", new() { ["Input.Name"] = "Office", ["Input.Kind"] = "Room", ["Input.ParentId"] = home.ToString() });
        var office = (await QueryAsync(db => db.Locations.SingleAsync(l => l.Name == "Office", Ct))).Id;

        foreach (var parent in (Guid[])[home, office])
            Assert.Contains("can't be in itself", await (await browser.SubmitAsync($"/locations/{home}", new() { ["Input.Name"] = "Home", ["Input.ParentId"] = parent.ToString() })).TextAsync());

        var device = Named("nas-1");
        device.LocationId = office;
        await AddAsync(device);
        Assert.Contains("nas-1", await browser.GetStringAsync($"/devices?location={home}", Ct)); // also what is in its rooms

        foreach (var id in (Guid[])[home, office])
        {
            var refused = await (await browser.SubmitAsync($"/locations/{id}", [], "?handler=Delete")).TextAsync();
            Assert.Contains("still in use", refused);
            Assert.Contains($"action=\"/locations/{id}\"", refused); // so Save doesn't delete
        }
        await browser.SubmitAsync($"/devices/{device.Id}", [], "?handler=Delete");
        Assert.Equal("/locations", (await browser.SubmitAsync($"/locations/{office}", [], "?handler=Delete")).Headers.Location?.ToString());
    }

    // ---- CSV ----

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient browser, string csv)
    {
        var token = Regex.Match(await browser.GetStringAsync("/devices/import", Ct), "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
        using var form = new MultipartFormDataContent { { new StringContent(token), "__RequestVerificationToken" }, { new StringContent(csv), "file", "devices.csv" } };
        return await browser.PostAsync("/devices/import", form, Ct);
    }

    [Fact]
    public async Task An_export_can_be_imported_again()
    {
        var browser = await _app.SignedInAsync(Role.Operator);
        await CreatedAsync(browser, "/locations/new", new() { ["Input.Name"] = "Home", ["Input.Kind"] = "Site" });
        const string Csv = "name,kind,location,tags,mac,addresses,warranty,support,notes\r\n"
            + "nas-1,Storage,home,\"backup, media\",00:00:5e:00:53:01 00:00:5e:00:53:02,192.0.2.10,2028-01-31,2029-06-30,\"Says \"\"hello\"\"\nand more\"\r\n"
            + "'=1+1,Access point,,,,192.0.2.11,,,\r\n";
        var response = await UploadAsync(browser, Csv);
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, await response.TextAsync());

        var export = await browser.GetStringAsync("/devices/export", Ct);
        Assert.Contains("'=1+1,AccessPoint", export); // a spreadsheet must not run it
        await QueryAsync(db => db.Devices.ExecuteDeleteAsync(Ct));
        Assert.Equal(HttpStatusCode.Redirect, (await UploadAsync(browser, export)).StatusCode);
        Assert.Equal(export, await browser.GetStringAsync("/devices/export", Ct));

        var nas = (await QueryAsync(db => db.Devices.Include(d => d.Interfaces).ToListAsync(Ct))).Single(d => d.Name == "nas-1");
        Assert.Equal(("Says \"hello\"\nand more", 2), (nas.Notes, nas.Interfaces.Count));
        Assert.NotNull(nas.LocationId);
        Assert.Equal(new(2029, 6, 30), nas.SupportEndsOn);
    }

    [Fact]
    public async Task An_export_starts_with_the_interface_that_has_the_addresses()
    {
        var device = Named("nas-1");
        foreach (var (name, mac) in (ValueTuple<string, string>[])[("a", "00005E005303"), ("c", "00005E005302"), ("b", "00005E005301")])
            device.Interfaces.Add(new() { DeviceId = device.Id, Name = name, Mac = PhysicalAddress.Parse(mac) });
        device.Interfaces[1].Addresses.Add(new() { InterfaceId = device.Interfaces[1].Id, Ip = IPAddress.Parse("192.0.2.10") });
        device.Interfaces[1].Addresses.Add(new() { InterfaceId = device.Interfaces[1].Id, Ip = IPAddress.Parse("192.0.2.9") });
        await AddAsync(device);
        Assert.Contains("00:00:5e:00:53:02 00:00:5e:00:53:03 00:00:5e:00:53:01,192.0.2.9 192.0.2.10", await (await _app.SignedInAsync(Role.Viewer)).GetStringAsync("/devices/export", Ct));
    }

    [Fact]
    public async Task An_import_with_a_mistake_adds_nothing()
    {
        var browser = await _app.SignedInAsync(Role.Operator);
        var html = await (await UploadAsync(browser, "name;kind;mac;location;warranty\nnas-1;Storage;;;\n;Toaster;zz;Attic;31-01-2028\n")).TextAsync();
        foreach (var expected in (string[])["Device 2: it has no name", "\"Toaster\" is not one of", "\"zz\" is not a MAC address", "no location \"Attic\"", "write the date"])
            Assert.Contains(expected, html);
        Assert.Contains("no column \"name\"", await (await UploadAsync(browser, "a,b\n1,2")).TextAsync());
        Assert.Equal(0, await QueryAsync(db => db.Devices.CountAsync(Ct)));
    }

    // ---- Rules without a database ----

    [Theory]
    [InlineData("192.0.2.77/24", "192.0.2.0/24")]
    [InlineData("192.0.2.77/26", "192.0.2.64/26")]
    [InlineData("0.0.0.0/0", "0.0.0.0/0")]
    [InlineData("2001:db8::5/32", "2001:db8::/32")]
    [InlineData("192.0.2.0", null)]
    [InlineData("192.0.2.0/-1", null)]
    [InlineData("example/24", null)]
    public void Ranges_are_read_as_people_write_them(string text, string? expected) => Assert.Equal(expected, Network.ParsePrefix(text)?.ToString());

    [Fact]
    public void An_address_plan_says_what_every_address_is_for()
    {
        static AddressRange Range(string first, string last, RangeKind kind) => new() { First = IPAddress.Parse(first), Last = IPAddress.Parse(last), Kind = kind };
        var network = new Network { Prefix = IPNetwork.Parse("192.0.2.0/28"), Gateway = IPAddress.Parse("192.0.2.1") };
        // Without the network's own address and the broadcast address. A reservation inside a pool counts as reserved.
        var plan = AddressPlan.Of(network, [Range("192.0.2.8", "192.0.2.12", RangeKind.Dhcp), Range("192.0.2.10", "192.0.2.10", RangeKind.Reserved)], [IPAddress.Parse("192.0.2.3"), IPAddress.Parse("198.51.100.1")])!;
        Assert.Equal(["1-1 1 gateway", "2-2 1 free", "4-7 4 free", "8-9 2 Dhcp", "10-10 1 Reserved", "11-12 2 Dhcp", "13-14 2 free"],
            plan.Blocks.Select(b => $"{b.First.GetAddressBytes()[3]}-{b.Last.GetAddressBytes()[3]} {b.Count} {(b.IsGateway ? "gateway" : b.Range?.Kind.ToString() ?? "free")}"));
        Assert.Equal((14, 1, 7, "192.0.2.2"), (plan.Total, plan.InUse, plan.Free, plan.NextFree!.ToString()));

        foreach (var prefix in (string?[])["192.0.2.0/31", "10.0.0.0/8", "2001:db8::/64", null])
            Assert.Null(AddressPlan.Of(new() { Prefix = Network.ParsePrefix(prefix) }, [], []));
        Assert.Equal(65534, AddressPlan.Of(new() { Prefix = IPNetwork.Parse("10.0.0.0/16") }, [], [])!.Free);
    }
}
