using System.Net;
using System.Net.NetworkInformation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Integrations.Gate;
using Sockless.Nexus.Integrations.Port;

namespace Sockless.Nexus.Tests;

/// <summary>Where a backend leads, without a database.</summary>
public sealed class DestinationTests
{
    private static Device Device(string name, params string[] ips)
    {
        var device = new Device();
        device.Entered.Name = name;
        device.Interfaces.Add(new() { Name = "eth0", Addresses = { } });
        foreach (var ip in ips)
            device.Interfaces[0].Addresses.Add(new() { Ip = IPAddress.Parse(ip) });
        return device;
    }

    private static ContainerFact Container(string name, int? port = null, string? bind = null, string? ip = null, string? service = null, string? stack = null, string mode = "bridge", string state = "running") => new(name)
    {
        State = state, Service = service, Stack = stack, NetworkMode = mode, Ports = port is { } p ? [new(bind is null ? null : IPAddress.Parse(bind), p, 80, "tcp")] : [], Networks = [new("net", ip is null ? null : IPAddress.Parse(ip))],
    };

    private static ContainerHost Host(string name, string? address, params ContainerFact[] containers) => new() { Key = name, Facts = new(name) { Name = name, Address = address, Containers = [.. containers] } };

    private static string Answer(Destination to) => to.Container is { } container ? $"{container.Name} on {to.Host!.Facts.Name}" : to.Device?.Name ?? "?";

    [Fact]
    public void A_published_port_leads_to_its_container()
    {
        var web = Device("web", "192.0.2.20", "198.51.100.20");
        var exposures = new Exposures([Host("docker", "192.0.2.20", Container("shop", 8080), Container("inside", 9000, "127.0.0.1"), Container("other", 7000, "198.51.100.20"))], [web]);
        var shop = exposures.Resolve("http://192.0.2.20:8080/start");
        Assert.Equal(("shop on docker", "web", true), (Answer(shop), shop.Device!.Name, shop.IsByAddress));
        Assert.Equal("shop on docker", Answer(exposures.Resolve("http://198.51.100.20:8080"))); // another address of the same machine
        Assert.Equal("other on docker", Answer(exposures.Resolve("http://198.51.100.20:7000")));

        // Bound to another address, or not published at all: only the machine is known.
        foreach (var url in (string[])["http://192.0.2.20:7000", "http://192.0.2.20:9000", "http://192.0.2.20"])
        {
            var to = exposures.Resolve(url);
            Assert.Equal((null, "web"), (to.Container, to.Device!.Name));
            Assert.Contains("No container on docker publishes port", to.How);
        }
    }

    [Fact]
    public void A_chosen_device_counts_before_an_address()
    {
        var (web, mail) = (Device("web", "192.0.2.20"), Device("mail", "192.0.2.25"));
        var host = Host("local", null, Container("shop", 8080));
        Assert.Null(new Exposures([host], [web, mail]).DeviceOf(host));
        host.DeviceId = mail.Id;
        var to = new Exposures([host], [web, mail]).Resolve("http://192.0.2.25:8080");
        Assert.Equal(("shop on local", "mail", false), (Answer(to), to.Device!.Name, to.IsByAddress));
    }

    [Fact]
    public void Nothing_is_guessed_when_several_fit()
    {
        var twice = new Exposures([Host("a", null, Container("web", ip: "172.18.0.2")), Host("b", null, Container("web", ip: "172.18.0.2"))], [Device("one", "192.0.2.9"), Device("two", "192.0.2.9")]);
        foreach (var url in (string[])["http://web:80", "http://172.18.0.2", "http://192.0.2.9"])
        {
            var to = twice.Resolve(url);
            Assert.False(to.IsKnown);
            Assert.StartsWith("More than one", to.How);
        }
        // A host whose address two devices have is nobody's either.
        var host = Host("c", "192.0.2.9");
        Assert.Null(new Exposures([host], [Device("one", "192.0.2.9"), Device("two", "192.0.2.9")]).DeviceOf(host));
    }

    [Fact]
    public void Names_lead_to_containers_and_services_but_never_to_devices()
    {
        var exposures = new Exposures([Host("docker", "docker.example.com", Container("shop-web-1", service: "web", stack: "shop", state: "exited"), Container("shop-web-2", service: "web", stack: "shop"), Container("wiki", 3000))], [Device("nas", "192.0.2.30")]);
        var web = exposures.Resolve("http://web");
        Assert.Equal(("shop-web-2 on docker", 2), (Answer(web), web.Copies));
        Assert.Equal("wiki on docker", Answer(exposures.Resolve("http://WIKI:3000")));
        Assert.Equal("wiki on docker", Answer(exposures.Resolve("http://docker.example.com:3000")));
        Assert.False(exposures.Resolve("http://nas").IsKnown);
        Assert.Contains("doesn't look up names", exposures.Resolve("http://nas.example.com").How);
        Assert.Contains("proxy itself", exposures.Resolve("http://localhost:81").How);
        Assert.False(exposures.Resolve("not an address").IsKnown);
    }

    [Fact]
    public void What_is_gone_or_retired_is_not_followed()
    {
        var web = Device("web", "192.0.2.20");
        web.Status = DeviceStatus.Retired;
        var host = Host("docker", "192.0.2.20", Container("shop", 8080));
        host.MissingSince = DateTimeOffset.UtcNow;
        Assert.False(new Exposures([host], [web]).Resolve("http://192.0.2.20:8080").IsKnown);
    }

    [Fact]
    public void A_container_in_the_network_of_its_host_is_mentioned()
    {
        var to = new Exposures([Host("docker", "192.0.2.20", Container("home", mode: "host"))], [Device("web", "192.0.2.20")]).Resolve("http://192.0.2.20:8123");
        Assert.Equal((null, "web"), (to.Container, to.Device!.Name));
        Assert.Contains("home on docker", to.How);
        var vpn = new Exposures([Host("docker", "192.0.2.20", Container("vpn", 8080), Container("torrents", mode: "container:vpn"))], []).Resolve("http://192.0.2.20:8080");
        Assert.Equal("vpn on docker", Answer(vpn));
        Assert.Contains("torrents", vpn.How);
    }

    [Fact]
    public void A_site_is_open_when_any_part_of_it_is()
    {
        AccessFact lan = new("LAN", SiteAccess.LanOnly, null), all = new("Everyone", SiteAccess.Public, null), odd = new("New kind", SiteAccess.Unknown, null);
        var site = new SiteFact("1") { IsEnabled = true, Access = lan, Backend = "http://a" };
        Assert.False(site.IsOpen);
        Assert.True((site with { Access = odd }).IsOpen);
        Assert.True((site with { Paths = [new("/x", "http://a", all, false)] }).IsOpen);
        Assert.False((site with { IsEnabled = false, Access = all }).IsOpen);
        Assert.Equal(["Can be reached from the internet now (Everyone)", "It leads to http://b now, not to http://a"], Site.Compare(site, site with { Access = all, Backend = "http://b" }));
        Assert.Empty(Site.Compare(site, site with { InMaintenance = true }));
    }
}

/// <summary>Reading Sockless Gate and Sockless Port, and the pages that bring both together.</summary>
public sealed class ExposureTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private readonly FakeGate _gate = new();
    private readonly FakePort _port = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _gate.DisposeAsync();
        await _port.DisposeAsync();
    }

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private async Task<Guid> SourceAsync(SourceKind kind)
    {
        await _app.ReadyAsync();
        var source = new Source { Name = kind.ToString(), Kind = kind, Address = "https://192.0.2.1/" };
        await QueryAsync(db => { db.Sources.Add(source); return db.SaveChangesAsync(Ct); });
        return source.Id;
    }

    /// <summary>Reads the fake, and stores what it said the way the runner does.</summary>
    private async Task<Snapshot> ReadAsync(Guid source, FakeHttps fake)
    {
        if (fake.Address == "")
            await fake.StartAsync();
        var snapshot = fake == _gate ? await new GateCollector().CollectAsync(Connection(FakeGate.Token), Ct) : await new PortCollector().CollectAsync(Connection(FakePort.Token), Ct);
        await StoreAsync(source, snapshot);
        return snapshot;

        SourceConnection Connection(string token) => new(fake.Address, new Dictionary<string, string> { ["token"] = token }, fake.Fingerprint);
    }

    private async Task StoreAsync(Guid source, Snapshot snapshot)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        await CollectionRunner.SaveAsync(db, scope.ServiceProvider.GetRequiredService<Reconciler>(), await db.Sources.SingleAsync(s => s.Id == source, Ct), snapshot, null, DateTimeOffset.UtcNow, Ct);
    }

    private async Task<Device> DeviceAsync(string name, string ip)
    {
        await _app.ReadyAsync();
        var device = new Device();
        device.Entered.Name = name;
        device.Entered.Kind = DeviceKind.VirtualMachine;
        device.Interfaces.Add(new() { Name = "eth0", Mac = PhysicalAddress.Parse("00005E0053" + ip.Split('.')[3].PadLeft(2, '0')[^2..]), Addresses = { new InterfaceAddress { Ip = IPAddress.Parse(ip) } } });
        await QueryAsync(db => { db.Devices.Add(device); return db.SaveChangesAsync(Ct); });
        return device;
    }

    private Task<List<string>> EventsAsync() => QueryAsync(db => db.Events.OrderBy(e => e.Id).Select(e => e.Subject + ": " + e.Text).ToListAsync(Ct));

    // ---- Reading ----

    [Fact]
    public async Task Gate_gives_sites_with_who_gets_in_and_where_they_lead()
    {
        _gate.Hosts.Add(FakeGate.Host(6, "New", "new.example.com", "http://192.0.2.7", new { name = "Something new", kind = "ByInvitation", summary = "?" }));
        var snapshot = await ReadAsync(await SourceAsync(SourceKind.Gate), _gate);
        Assert.True(snapshot.IsComplete);
        Assert.Equal("6 sites", snapshot.Summary);
        Assert.Empty(snapshot.Devices);
        var shop = snapshot.Sites[0];
        Assert.Equal(("shop.example.com", "http://192.0.2.20:8080", SiteAccess.Public, "Standard", true), (shop.Address, shop.Backend, shop.Access.Kind, shop.Firewall, shop.IsOpen));
        Assert.Equal(["/admin LanOnly False", "/api  True"], shop.Paths.Select(p => $"{p.Path} {p.Access?.Kind} {p.SkipsSignIn}"));
        Assert.Equal([true, true, false, true, false, true], snapshot.Sites.Select(s => s.IsOpen)); // a kind of access that Nexus doesn't know counts as open
        Assert.Equal(["GET /api/v1/hosts"], _gate.Requests);
    }

    [Fact]
    public async Task Port_gives_container_hosts_and_an_offline_one_makes_it_partial()
    {
        _port.Endpoints.Add(FakePort.Offline(3, "docker-far", "192.0.2.77"));
        var snapshot = await ReadAsync(await SourceAsync(SourceKind.Port), _port);
        Assert.Equal("docker-far: Offline: the agent does not answer.", Assert.Single(snapshot.Problems));
        Assert.Equal(("5 containers on 3 hosts", 5), (snapshot.Summary, snapshot.Count));
        var web = snapshot.ContainerHosts[1];
        Assert.Equal(("192.0.2.20", "Docker 29.1.0"), (web.Address, web.Engine));
        Assert.Equal(new PublishedPortFact(null, 8080, 80, "tcp"), Assert.Single(web.Containers[0].Ports));
        Assert.Equal(["GET /api/inventory", "GET /api/inventory/images"], _port.Requests);
        var scan = snapshot.ImageScans[0];
        Assert.Equal((web.Containers[0].ImageId, "debian 12", 1, 1, 2, new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero)), (scan.ImageId, scan.System, scan.Critical, scan.High, scan.Medium, scan.ScannedAt!.Value));
        Assert.Equal([new("CVE-2026-0001", "openssl", "3.0.1", "3.0.2", Severity.Critical, "Example"), new("GHSA-aaaa-bbbb-cccc", "example", "1.0", "1.1", Severity.High, null)], scan.Findings);
    }

    [Fact]
    public async Task Scans_of_images_are_shown_and_stay_when_they_can_not_be_read()
    {
        var source = await SourceAsync(SourceKind.Port);
        await QueryAsync(async db => { db.VulnerabilityFeeds.Add(new() { Name = VulnerabilityFeed.Exploited, Items = ["CVE-2026-0001"] }); return await db.SaveChangesAsync(Ct); });
        await ReadAsync(source, _port);
        var browser = await _app.SignedInAsync(Role.Operator);
        var html = await browser.GetStringAsync("/software/images", Ct);
        Assert.Contains("shop-web-1 on docker-web", html);
        Assert.Contains("1 used in attacks", html);
        Assert.Contains("Not scanned", html);
        var id = await QueryAsync(db => db.ImageScans.Where(s => s.ImageId == "sha256:example/shop:4").Select(s => s.Id).SingleAsync(Ct));
        html = await browser.GetStringAsync($"/software/images/{id}", Ct);
        Assert.Contains("https://github.com/advisories/GHSA-aaaa-bbbb-cccc", html);
        Assert.Contains("Used in attacks", html);
        Assert.Equal("/access-denied", (await (await _app.SignedInAsync(Role.Viewer)).GetAsync($"/software/images/{id}", Ct)).Headers.Location?.AbsolutePath);

        // An endpoint that is offline makes it partial, and then nothing is gone.
        _port.Scans = [];
        _port.Endpoints.Add(FakePort.Offline(3, "docker-far", null));
        await ReadAsync(source, _port);
        Assert.Equal(2, await QueryAsync(db => db.ImageScans.CountAsync(Ct)));
        _port.Endpoints.RemoveAt(_port.Endpoints.Count - 1);
        await ReadAsync(source, _port);
        Assert.Equal(0, await QueryAsync(db => db.ImageScans.CountAsync(Ct)));

        // An older Port is no problem.
        _port.Scans = null;
        var old = await ReadAsync(source, _port);
        Assert.Contains("Update Port", Assert.Single(old.Notes));
        Assert.True(old.IsComplete);
    }

    [Fact]
    public async Task What_is_not_a_usable_answer_fails_instead_of_looking_empty()
    {
        await _gate.StartAsync();
        await _port.StartAsync();
        SourceConnection To(FakeHttps fake, string token = "wrong", string? pin = null) => new(fake.Address, new Dictionary<string, string> { ["token"] = token }, pin ?? fake.Fingerprint);
        Assert.Contains("refused", (await Assert.ThrowsAsync<HttpStatusException>(() => new GateCollector().CollectAsync(To(_gate), Ct))).Message);
        Assert.Contains("refused", (await Assert.ThrowsAsync<HttpStatusException>(() => new PortCollector().CollectAsync(To(_port), Ct))).Message);
        _gate.Status = 503;
        Assert.Contains("still starting", (await Assert.ThrowsAsync<SourceException>(() => new GateCollector().CollectAsync(To(_gate, FakeGate.Token), Ct))).Message);
        // Each at the address of the other: an older version without the list looks the same.
        Assert.Contains("Update Gate", (await Assert.ThrowsAsync<SourceException>(() => new GateCollector().CollectAsync(To(_port), Ct))).Message);
        Assert.Contains("Update Port", (await Assert.ThrowsAsync<SourceException>(() => new PortCollector().CollectAsync(To(_gate), Ct))).Message);

        // With an unknown certificate, the token isn't sent.
        _gate.Requests.Clear();
        await Assert.ThrowsAsync<UntrustedSourceException>(() => new GateCollector().CollectAsync(To(_gate, FakeGate.Token, new string('A', 64)), Ct));
        Assert.Empty(_gate.Requests);
    }

    [Theory]
    [InlineData("gate.example.com", "https://gate.example.com:8444/", "https://gate.example.com:443/")]
    [InlineData("https://192.0.2.2:9443/x", "https://192.0.2.2:9443/", "https://192.0.2.2:9443/")]
    [InlineData("http://192.0.2.2", null, null)]
    public void Addresses(string text, string? gate, string? port) => Assert.Equal((gate, port), (new GateCollector().ParseAddress(text), new PortCollector().ParseAddress(text)));

    // ---- Storing ----

    [Fact]
    public async Task Sites_come_and_go_and_the_history_says_so()
    {
        var gate = await SourceAsync(SourceKind.Gate);
        await ReadAsync(gate, _gate);
        Assert.Equal(["Gate: Read completely for the first time, with 5 sites"], await EventsAsync()); // not every site
        var id = await QueryAsync(db => db.Sites.Where(s => s.Key.EndsWith("3")).Select(s => s.Id).SingleAsync(Ct));

        _gate.Hosts[2] = FakeGate.Host(3, "Hypervisor", "pve.example.com", "https://192.0.2.5:8006");
        _gate.Hosts.RemoveAt(4);
        _gate.Hosts.Add(FakeGate.Host(6, "Photos", "photos.example.com", "http://192.0.2.7"));
        await ReadAsync(gate, _gate);
        Assert.Equal(["pve.example.com: Can be reached from the internet now (Everyone)", "photos.example.com: Published by Gate, and can be reached from the internet", "test.example.com: Not published by Gate any more"], (await EventsAsync()).Skip(1));
        Assert.Equal(id, await QueryAsync(db => db.Sites.Where(s => s.Key.EndsWith("3")).Select(s => s.Id).SingleAsync(Ct)));

        // Only a complete answer says that something is gone.
        var partial = new Snapshot();
        partial.Problems.Add("Something could not be read");
        await StoreAsync(gate, partial);
        Assert.Equal(5, await QueryAsync(db => db.Sites.CountAsync(Ct)));
        Assert.Empty(await QueryAsync(db => db.Devices.ToListAsync(Ct)));
    }

    [Fact]
    public async Task A_container_host_keeps_its_containers_and_its_device()
    {
        var web = await DeviceAsync("web", "192.0.2.20");
        var port = await SourceAsync(SourceKind.Port);
        await ReadAsync(port, _port);
        Assert.Single(await QueryAsync(db => db.Devices.ToListAsync(Ct))); // containers are no devices
        await QueryAsync(db => db.ContainerHosts.Where(h => h.Key == "2").ExecuteUpdateAsync(h => h.SetProperty(x => x.DeviceId, web.Id), Ct));
        Task<ContainerHost> HostAsync() => QueryAsync(db => db.ContainerHosts.SingleAsync(h => h.Key == "2", Ct));
        var before = await HostAsync();

        _port.Endpoints[1] = FakePort.Offline(2, "docker-web", "192.0.2.20");
        await ReadAsync(port, _port);
        var offline = await HostAsync();
        Assert.Equal((3, before.LastSeenAt, web.Id, "Docker 29.1.0"), (offline.Facts.Containers.Count, offline.LastSeenAt, offline.DeviceId, offline.Facts.Engine));
        Assert.Contains("does not answer", offline.Problem);

        _port.Endpoints.RemoveAt(1);
        await ReadAsync(port, _port);
        Assert.NotNull((await HostAsync()).MissingSince);
        _port.Endpoints.Add(FakePort.Endpoint(2, "docker-web", "192.0.2.20"));
        await ReadAsync(port, _port);
        var back = await HostAsync();
        Assert.Equal((null, null, 0, web.Id), (back.MissingSince, back.Problem, back.Facts.Containers.Count, back.DeviceId));
    }

    [Fact]
    public async Task A_container_on_the_lan_stays_one_device_when_it_gets_another_mac_address()
    {
        var web = await DeviceAsync("web", "192.0.2.20");
        var (port, firewall) = (await SourceAsync(SourceKind.Port), await SourceAsync(SourceKind.PfSense));
        var at = DateTimeOffset.UtcNow;
        Task<Device> ContainerAsync() => QueryAsync(db => db.Devices.Include(d => d.Interfaces).ThenInclude(i => i.Addresses).SingleAsync(d => d.Id != web.Id, Ct));
        Task ArpAsync(params string[] macs) // as pfSense tells it: only a MAC address with an address
        {
            var seen = new Snapshot();
            seen.Devices.AddRange(macs.Select(m => new DeviceFact("mac/" + m) { Interfaces = [new((string?)null) { Mac = MacAddress.Parse(m), Addresses = [new(IPAddress.Parse("192.0.2.4"), LastSeenAt: at)] }] }));
            return StoreAsync(firewall, seen);
        }
        void Runs(string? mac, string name = "dns") => _port.Endpoints[1] = FakePort.Endpoint(2, "docker-web", "192.0.2.20", FakePort.OnLan(name, mac, mac is null ? null : "192.0.2.4"), FakePort.OnLan("same-mac-as-host", "02:00:00:00:00:77", "192.0.2.5", "ipvlan"));

        // The firewall saw it first, as something with a made-up address.
        await ArpAsync("02:00:00:00:00:01");
        Assert.True((await ContainerAsync()).IsTransient);
        Runs("02:00:00:00:00:01");
        var snapshot = await ReadAsync(port, _port);
        Assert.Equal(("4 containers on 2 hosts", 4), (snapshot.Summary, snapshot.Count));
        var dns = await ContainerAsync();
        Assert.Equal(("dns", DeviceKind.Container, false, true, null), (dns.Name, dns.Kind, dns.IsTransient, dns.IsRunning, dns.HostId));

        // Made again. The firewall notices first again, and then Port tells whose address that is.
        await QueryAsync(db => db.ContainerHosts.Where(h => h.Key == "2").ExecuteUpdateAsync(h => h.SetProperty(x => x.DeviceId, web.Id), Ct));
        await ArpAsync("02:00:00:00:00:01", "02:00:00:00:00:02");
        Assert.Equal(3, await QueryAsync(db => db.Devices.CountAsync(Ct)));
        Runs("02:00:00:00:00:02");
        await ReadAsync(port, _port);
        var again = await ContainerAsync();
        Assert.Equal((dns.Id, web.Id), (again.Id, again.HostId));
        Assert.Equal("020000000002", again.Interfaces.Single(i => i.Addresses.Exists(a => a.Ip.Equals(IPAddress.Parse("192.0.2.4")))).Mac!.ToString());

        var network = new Domain.Network { Name = "Lab", Prefix = IPNetwork.Parse("192.0.2.0/24") };
        await QueryAsync(db => { db.Networks.Add(network); return db.SaveChangesAsync(Ct); });
        var html = await (await _app.SignedInAsync(Role.Viewer)).GetStringAsync($"/networks/{network.Id}", Ct);
        Assert.Contains($"<a href=\"/devices/{dns.Id}\">dns</a>", html);
        Assert.DoesNotContain("Conflict", html);

        // It is no way to anything that Nexus manages, so it makes no gap in the protected paths.
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var topology = scope.ServiceProvider.GetRequiredService<TopologyReader>();
            await QueryAsync(db => db.ContainerHosts.ExecuteUpdateAsync(h => h.SetProperty(x => x.DeviceId, (Guid?)null), Ct));
            Assert.DoesNotContain(dns.Id, (await topology.ProtectAsync(await topology.ReadAsync(Ct), Ct)).Devices.Keys);
        }

        // The name that Compose uses for a moment is no other device, and a stopped one isn't gone.
        Runs("02:00:00:00:00:03", "0123456789ab_dns");
        Assert.Empty((await ReadAsync(port, _port)).Devices);
        Runs(null);
        await ReadAsync(port, _port);
        var stopped = await ContainerAsync();
        Assert.Equal((dns.Id, false, DeviceStatus.Active), (stopped.Id, stopped.IsRunning, stopped.Status));
    }

    [Fact]
    public async Task Merging_devices_moves_the_container_host()
    {
        var (web, same) = (await DeviceAsync("web", "192.0.2.20"), await DeviceAsync("web again", "192.0.2.21"));
        await ReadAsync(await SourceAsync(SourceKind.Port), _port);
        await QueryAsync(db => db.ContainerHosts.Where(h => h.Key == "1").ExecuteUpdateAsync(h => h.SetProperty(x => x.DeviceId, same.Id), Ct));
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            Assert.NotNull(await scope.ServiceProvider.GetRequiredService<Reconciler>().MergeAsync(web.Id, same.Id, Ct));
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(web.Id, await QueryAsync(db => db.ContainerHosts.Where(h => h.Key == "1").Select(h => h.DeviceId).SingleAsync(Ct)));
    }

    // ---- Pages ----

    [Fact]
    public async Task The_way_from_a_visitor_to_the_device_is_shown()
    {
        var (web, server, core) = (await DeviceAsync("web", "192.0.2.20"), await DeviceAsync("server", "192.0.2.31"), await DeviceAsync("sw-core", "192.0.2.32"));
        await QueryAsync(async db =>
        {
            var port = new Domain.NetworkInterface { DeviceId = core.Id, Name = "Port 7" };
            db.Interfaces.Add(port);
            db.Links.Add(new() { DeviceId = server.Id, UplinkId = core.Id, UplinkInterfaceId = port.Id });
            (await db.Devices.SingleAsync(d => d.Id == web.Id, Ct)).ParentId = server.Id;
            (await db.Devices.SingleAsync(d => d.Id == core.Id, Ct)).Entered.Kind = DeviceKind.Router;
            return await db.SaveChangesAsync(Ct);
        });
        await ReadAsync(await SourceAsync(SourceKind.Gate), _gate);
        await ReadAsync(await SourceAsync(SourceKind.Port), _port);
        var viewer = await _app.SignedInAsync(Role.Viewer);

        var map = await viewer.GetStringAsync("/exposures", Ct);
        foreach (var expected in (string[])["The internet", "Local network", "shop.example.com/admin", "sign-in with Authentik", "Exited, example/shop-api:4", "Sends visitors on", $"href=\"/devices/{web.Id}\"", "data-from=", "aria-current=\"true\">Map</a>", "/exposures/hosts/"])
            Assert.Contains(expected, map);
        Assert.DoesNotContain("<th>Who gets in</th>", map);
        Assert.Contains("aria-current=\"true\">Map</a>", await viewer.GetStringAsync("/exposures?view=9", Ct));

        var list = await viewer.GetStringAsync("/exposures?view=table", Ct);
        Assert.DoesNotContain("map-drawing", list);
        // One view at a time.
        var hosts = await viewer.GetStringAsync("/exposures?view=hosts", Ct);
        Assert.Contains("aria-current=\"true\">Container hosts: 2</a>", hosts);
        Assert.Contains("<h2>Container hosts</h2>", hosts);
        Assert.DoesNotContain("<h2>Container hosts</h2>", map + list);
        Assert.DoesNotContain("map-drawing", hosts);
        Assert.DoesNotContain("<th>Who gets in</th>", hosts);
        Assert.True(list.IndexOf("Reachable from the internet", StringComparison.Ordinal) < list.IndexOf("shop.example.com", StringComparison.Ordinal));
        Assert.True(list.IndexOf("Only from the local network", StringComparison.Ordinal) < list.IndexOf("pve.example.com", StringComparison.Ordinal));
        Assert.True(list.IndexOf("Turned off", StringComparison.Ordinal) < list.IndexOf("test.example.com", StringComparison.Ordinal));
        foreach (var expected in (string[])["example/shop:4", "example/wiki:2", "Sign-in with Authentik", "Exited", $"/devices/{web.Id}", "https://shop.example.com/"])
            Assert.Contains(expected, list);

        var shop = await QueryAsync(db => db.Sites.Where(s => s.Key.EndsWith("1")).Select(s => s.Id).SingleAsync(Ct));
        var page = await viewer.GetStringAsync($"/exposures/{shop}", Ct);
        foreach (var expected in (string[])["container shop-web-1 takes them", "container shop-api-1 takes them", "docker-web", "/admin", "Which runs on <a", "Which is plugged into <a", "sw-core</a> (Port 7)", $"/devices/{web.Id}", "Only known by its address"])
            Assert.Contains(expected, page);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/exposures/{Guid.NewGuid()}", Ct)).StatusCode);

        // And the other way round, from the device.
        var device = await viewer.GetStringAsync($"/devices/{web.Id}", Ct);
        Assert.Contains($"/exposures/{shop}", device);
        Assert.Contains("example/postgres:18", device);
        foreach (var token in (string[])[FakeGate.Token, FakePort.Token])
            Assert.DoesNotContain(token, map + list + page + device);
    }

    [Fact]
    public async Task Only_who_may_edit_the_inventory_says_which_device_a_host_is()
    {
        var web = await DeviceAsync("web", "192.0.2.50");
        await ReadAsync(await SourceAsync(SourceKind.Port), _port);
        var url = "/exposures/hosts/" + await QueryAsync(db => db.ContainerHosts.Where(h => h.Key == "1").Select(h => h.Id).SingleAsync(Ct));
        var (viewer, @operator) = (await _app.SignedInAsync(Role.Viewer), await _app.SignedInAsync(Role.Operator));
        Task<Guid?> ChosenAsync() => QueryAsync(db => db.ContainerHosts.Where(h => h.Key == "1").Select(h => h.DeviceId).SingleAsync(Ct));

        var html = await viewer.GetStringAsync(url, Ct);
        Assert.Contains("example/wiki:2", html);
        Assert.DoesNotContain("Save device", html);
        Assert.Equal("/access-denied", (await viewer.SubmitAsync(url, new() { ["DeviceId"] = web.Id.ToString() })).Headers.Location?.AbsolutePath);
        Assert.Null(await ChosenAsync());

        Assert.Contains("Choose a device", await (await @operator.SubmitAsync(url, new() { ["DeviceId"] = Guid.NewGuid().ToString() })).TextAsync());
        Assert.Equal(url, (await @operator.SubmitAsync(url, new() { ["DeviceId"] = web.Id.ToString() })).Headers.Location?.ToString());
        Assert.Equal(web.Id, await ChosenAsync());
        Assert.Contains(await QueryAsync(db => db.Audit.ToListAsync(Ct)), a => a.Action == "container-host.device" && a.Target == "local");
        await @operator.SubmitAsync(url, new() { ["DeviceId"] = "" });
        Assert.Null(await ChosenAsync());
    }

    [Fact]
    public async Task Without_sources_it_says_what_to_add_and_a_failing_one_is_named()
    {
        var viewer = await _app.SignedInAsync(Role.Viewer);
        Assert.Contains("Add it as a source", await viewer.GetStringAsync("/exposures", Ct));
        var gate = await SourceAsync(SourceKind.Gate);
        await QueryAsync(db => db.Sources.ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, true).SetProperty(x => x.Failures, 1).SetProperty(x => x.NextRunAt, DateTimeOffset.UtcNow.AddDays(1)), Ct));
        Assert.Contains("Gate can&#x27;t be read", await viewer.GetStringAsync("/exposures", Ct));
        Assert.NotEqual(Guid.Empty, gate);
    }

    [Fact]
    public async Task It_is_added_like_any_other_source()
    {
        await _gate.StartAsync();
        var admin = await _app.SignedInAsync(Role.Admin);
        var url = (await admin.SubmitAsync("/sources/new/Gate", new() { ["Input.Name"] = "Gate", ["Input.Address"] = _gate.Address, ["Input.IntervalMinutes"] = "15", ["Input.Fields[token]"] = FakeGate.Token })).Headers.Location!.ToString();
        await admin.SubmitAsync(url, new() { ["fingerprint"] = _gate.Fingerprint }, "?handler=Trust");
        Assert.Contains("5 sites can be read", await (await admin.SubmitAsync(url, [], "?handler=Test")).TextAsync());
        Assert.DoesNotContain(FakeGate.Token, await admin.GetStringAsync(url + "/edit", Ct));
    }
}
