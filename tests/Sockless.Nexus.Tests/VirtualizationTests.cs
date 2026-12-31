using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Integrations.Proxmox;

namespace Sockless.Nexus.Tests;

/// <summary>Virtual machines, containers, hosts and clusters, apart from the devices that somebody can touch.</summary>
public sealed class VirtualizationTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private readonly FakeProxmox _proxmox = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _proxmox.DisposeAsync();
    }

    private Task<Snapshot> ReadProxmoxAsync() =>
        new ProxmoxCollector().CollectAsync(new(_proxmox.Address, new Dictionary<string, string> { ["token"] = FakeProxmox.Token, ["secret"] = FakeProxmox.Secret }, _proxmox.Fingerprint), Ct);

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

    private async Task ApplyAsync(Guid source, Snapshot snapshot)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        await scope.ServiceProvider.GetRequiredService<Reconciler>().ApplyAsync(await db.Sources.SingleAsync(s => s.Id == source, Ct), snapshot, DateTimeOffset.UtcNow, Ct);
        await db.SaveChangesAsync(Ct);
    }

    private static Snapshot Of(params DeviceFact[] facts)
    {
        var snapshot = new Snapshot();
        snapshot.Devices.AddRange(facts);
        return snapshot;
    }

    private static DeviceFact Machine(string name, int number, DeviceKind kind, string? on = null, bool? running = null, ClusterFact? cluster = null) => new(name)
    {
        IsWhole = true, Name = name, Kind = kind, ParentKey = on, IsRunning = running, Cluster = cluster,
        Interfaces = [new("eth0") { Mac = MacAddress.Parse($"02:00:00:00:20:{number:00}"), MacIsAssigned = true, Addresses = [new(IPAddress.Parse($"192.0.2.{number}"))] }],
    };

    [Fact]
    public async Task Proxmox_says_which_cluster_a_node_is_in()
    {
        _proxmox.Nodes["pve2"] = "192.0.2.6";
        _proxmox.Guests.Add(new(100, "web"));
        await _proxmox.StartAsync();
        var alone = await ReadProxmoxAsync();
        Assert.All(alone.Devices, d => Assert.Null(d.Cluster));
        Assert.Empty(alone.Notes);

        _proxmox.Cluster = "lab";
        var together = await ReadProxmoxAsync();
        Assert.Equal([new(_proxmox.ClusterId, "lab", true, true), new(_proxmox.ClusterId, "lab", true, true), null], together.Devices.Select(d => d.Cluster));

        _proxmox.Offline.Add("pve2");
        (_proxmox.ClusterId, var id) = (null, _proxmox.ClusterId); // before Proxmox VE had one
        var half = await ReadProxmoxAsync();
        Assert.NotNull(id);
        Assert.Equal([new(null, "lab", false, true), new(null, "lab", false, false), null], half.Devices.Select(d => d.Cluster));
    }

    [Fact]
    public async Task What_is_virtual_is_listed_apart_from_devices()
    {
        var lab = await SourceAsync(SourceKind.Proxmox, "Lab");
        // The firewall is a router to the network, and still a virtual machine.
        await ApplyAsync(lab, Of(Machine("pve", 1, DeviceKind.Server), Machine("web", 2, DeviceKind.VirtualMachine, "pve", true), Machine("dns", 3, DeviceKind.Container, "pve", false), Machine("fw", 4, DeviceKind.Router, "pve", true)));
        var viewer = await _app.SignedInAsync(Role.Viewer);

        var devices = await viewer.GetStringAsync("/devices", Ct);
        Assert.Contains(">pve</a>", devices);
        Assert.Contains("3 virtual machines and containers are listed apart", devices);
        foreach (var name in (string[])["web", "dns", "fw"])
        {
            Assert.DoesNotContain($">{name}</a>", devices);
            Assert.Contains($">{name}</a>", await viewer.GetStringAsync($"/devices?q={name}", Ct)); // a search looks everywhere
        }
        Assert.Contains(">web</a>", await viewer.GetStringAsync("/devices?kind=VirtualMachine", Ct));

        var machines = await viewer.GetStringAsync("/virtualization", Ct);
        Assert.Contains("aria-current=\"true\">Virtual machines: 2</a>", machines);
        Assert.Contains(">fw</a>", machines);
        Assert.DoesNotContain(">dns</a>", machines);
        var containers = await viewer.GetStringAsync("/virtualization?view=containers", Ct);
        Assert.Contains("aria-current=\"true\">Containers: 1</a>", containers);
        Assert.Contains(">dns</a>", containers);
        Assert.DoesNotContain(">web</a>", containers);
        Assert.Contains("No container matches", await viewer.GetStringAsync("/virtualization?view=containers&running=true", Ct));
        Assert.Contains("aria-current=\"true\">Virtual machines: 2</a>", await viewer.GetStringAsync("/virtualization?view=9", Ct));
        Assert.Contains("2 of 2", await viewer.GetStringAsync("/overview", Ct)); // the same as on the page behind it
    }

    [Fact]
    public async Task Containers_of_a_container_host_are_listed_once()
    {
        var lab = await SourceAsync(SourceKind.Proxmox, "Lab");
        await ApplyAsync(lab, Of(Machine("pve", 1, DeviceKind.Server), Machine("docker-vm", 2, DeviceKind.VirtualMachine, "pve", true)));
        var task = "proxy.1." + new string('a', 25);
        var snapshot = Of(Machine("proxy.1", 9, DeviceKind.Container, ContainerHost.ParentKey("1"), true));
        snapshot.ContainerHosts.Add(new("1") { Name = "docker", Address = "192.0.2.2", Engine = "Docker 29", Containers = [new("shop") { State = "running", Image = "example/shop:4", Stack = "store" }, new("old") { State = "exited", Image = "example/old:1" }, new(task) { State = "running", Image = "example/proxy:2" }] });
        snapshot.ContainerHosts.Add(new("2") { Name = "elsewhere", Address = "198.51.100.7", Containers = [new("wiki") { State = "running", Image = "example/wiki:2" }] });
        await ApplyAsync(await SourceAsync(SourceKind.Port, "Port"), snapshot);
        var viewer = await _app.SignedInAsync(Role.Viewer);

        var all = await viewer.GetStringAsync("/virtualization?view=containers", Ct);
        Assert.Contains("Containers: 4</a>", all); // the one with an address of its own is a device too
        foreach (var expected in (string[])["example/shop:4", "store", "Exited", $">{task}</a>", ">docker-vm</a>", ">elsewhere</a>"])
            Assert.Contains(expected, all);

        var machine = await QueryAsync(db => db.Devices.Where(d => d.Discovered.Name == "docker-vm").Select(d => d.Id).SingleAsync(Ct));
        var on = await viewer.GetStringAsync($"/virtualization?view=containers&on={machine}&running=true", Ct);
        Assert.Contains("example/shop:4", on);
        Assert.DoesNotContain("example/old:1", on);
        Assert.DoesNotContain("example/wiki:2", on);
        var found = await viewer.GetStringAsync("/virtualization?view=containers&q=wiki+elsewhere", Ct);
        Assert.Contains("example/wiki:2", found);
        Assert.DoesNotContain("example/shop:4", found);

        var hosts = await viewer.GetStringAsync("/virtualization?view=hosts", Ct);
        Assert.Contains("Hosts and clusters: 3</a>", hosts);
        foreach (var expected in (string[])["2 of 3 running", "1 of 1 running", "Docker 29", "Nobody said which device it is", "<h2>Hosts</h2>"])
            Assert.Contains(expected, hosts);
        Assert.DoesNotContain("example/shop:4", hosts); // one view at a time
    }

    [Fact]
    public async Task Hosts_are_shown_per_cluster()
    {
        ClusterFact Lab(bool online) => new("abc", "lab", false, online);
        await ApplyAsync(await SourceAsync(SourceKind.Proxmox, "First"), Of(Machine("pve1", 1, DeviceKind.Server, cluster: Lab(true)), Machine("pve2", 2, DeviceKind.Server, cluster: Lab(false)), Machine("web", 3, DeviceKind.VirtualMachine, "pve1", true)));
        // The same name, and still another cluster.
        await ApplyAsync(await SourceAsync(SourceKind.Proxmox, "Second"), Of(Machine("other", 4, DeviceKind.Server, cluster: new("def", "lab", true, true))));
        await ApplyAsync(await SourceAsync(SourceKind.Proxmox, "Third"), Of(Machine("single", 5, DeviceKind.Server), Machine("mail", 6, DeviceKind.VirtualMachine, "single", false)));
        var viewer = await _app.SignedInAsync(Role.Viewer);
        var html = await viewer.GetStringAsync("/virtualization?view=hosts", Ct);
        Assert.Contains("Hosts and clusters: 4</a>", html);
        Assert.Equal(3, html.Split("<h2>Cluster lab").Length + html.Split("<h2>Not in a cluster").Length - 2);
        foreach (var expected in (string[])["No quorum", "Has quorum", "Too few of its nodes are online", ">Offline</span>", "0 of 1 running"])
            Assert.Contains(expected, html);
    }
}
