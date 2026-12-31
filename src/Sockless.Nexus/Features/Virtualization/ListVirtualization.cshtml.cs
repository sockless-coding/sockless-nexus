using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Virtualization;

/// <summary>One at a time.</summary>
public enum VirtualizationView { Machines, Containers, Hosts }

/// <summary>
/// Virtual machines, containers, and the servers and clusters that they run on. Most containers are no devices, because they are made
/// again with every update. Those come from their container host, and are listed next to the ones that are.
/// </summary>
[Authorize(Capabilities.View)]
public sealed class ListVirtualizationModel(NexusDbContext db, ExposureReader reader) : PageModel
{
    public const int Most = 500;

    /// <param name="Device">Null for a container that only its container host knows.</param>
    /// <param name="Container">Null for one that no container host knows, such as one in Proxmox.</param>
    /// <param name="On">The device it runs on. Null when that isn't known.</param>
    public sealed record Row(Device? Device, ContainerFact? Container, ContainerHost? Host, Device? On)
    {
        public string Name => Container?.Name ?? Device!.Name;
        public bool IsRunning => Container?.IsRunning ?? Device is { IsRunning: true, Status: DeviceStatus.Active };

        /// <summary>One that is missing is neither running nor known to be shut down.</summary>
        public bool IsOff => Container is not null ? !Container.IsRunning : Device is { IsRunning: false, Status: DeviceStatus.Active };
    }

    /// <summary>A server with machines or containers on it.</summary>
    /// <param name="Device">Null for a container host of which nobody knows the device.</param>
    public sealed record HostRow(Device? Device, ClusterFact? Cluster, List<ContainerHost> Engines, List<Row> Machines, List<Row> Containers)
    {
        public string Name => Device?.Name ?? Engines[0].Facts.Name;
    }

    /// <param name="Cluster">Null for the servers that are in none.</param>
    public sealed record Group(ClusterFact? Cluster, List<HostRow> Hosts);

    [BindProperty(SupportsGet = true)] public VirtualizationView View { get; set; }
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }

    /// <summary>The device it runs on.</summary>
    [BindProperty(SupportsGet = true)] public Guid? On { get; set; }

    /// <summary>Only what is running, or only what is shut down.</summary>
    [BindProperty(SupportsGet = true)] public bool? Running { get; set; }

    public List<Row> Rows { get; private set; } = [];

    /// <summary>With the filters, also those that don't fit on the page.</summary>
    public int Found { get; private set; }
    public int Machines { get; private set; }
    public int Containers { get; private set; }
    public int Hosts { get; private set; }
    public List<Group> Groups { get; private set; } = [];

    /// <summary>What the rows of this view run on.</summary>
    public List<Device> Choices { get; private set; } = [];

    /// <summary>Sources whose last run failed: what is shown of them is old.</summary>
    public List<Source> Late { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        if (!Enum.IsDefined(View))
            View = VirtualizationView.Machines;
        var devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().Where(d => d.Status != DeviceStatus.Retired).ToListAsync(ct);
        var byId = devices.ToDictionary(d => d.Id);
        var read = await reader.ReadAsync(devices, ct);
        Late = await db.Sources.AsNoTracking().Where(s => (s.Kind == SourceKind.Proxmox || s.Kind == SourceKind.Port) && (!s.Enabled || s.Failures > 0 || s.IsUntrusted)).OrderBy(s => s.Name).ToListAsync(ct);
        var records = await db.Records.AsNoTracking().Where(r => r.DeviceId != null && r.MissingSince == null && db.Sources.Any(s => s.Id == r.SourceId && (s.Kind == SourceKind.Proxmox || s.Kind == SourceKind.Port))).OrderBy(r => r.SourceId).ToListAsync(ct);

        Device? OnOf(Device device) => device.HostId is { } id ? byId.GetValueOrDefault(id) : null;
        var virtuals = devices.Where(d => d.IsVirtual).ToList();
        List<Row> machines = [.. virtuals.Where(d => d.Kind != DeviceKind.Container).Select(d => new Row(d, null, null, OnOf(d)))];

        // A container with an address of its own on the LAN is in both lists, and belongs here once.
        var own = records.Where(r => r.Facts.ParentKey is not null && byId.ContainsKey(r.DeviceId!.Value)).ToLookup(r => (r.SourceId, r.Facts.ParentKey!));
        List<Row> containers = [];
        foreach (var host in read.Hosts.Where(h => h.MissingSince is null))
        {
            var (on, here) = (read.Exposures.DeviceOf(host)?.Device, own[(host.SourceId, ContainerHost.ParentKey(host.Key))].ToList());
            containers.AddRange(host.Facts.Containers.Select(c => new Row(here.Find(r => IsNamed(c.Name, r.Facts.Name)) is { } record ? byId[record.DeviceId!.Value] : null, c, host, on)));
        }
        var listed = containers.Select(r => r.Device?.Id).OfType<Guid>().ToHashSet();
        containers.AddRange(virtuals.Where(d => d.Kind == DeviceKind.Container && !listed.Contains(d.Id)).Select(d => new Row(d, null, null, OnOf(d))));

        Groups = GroupsOf(byId, read, records, machines, containers);
        (Machines, Containers, Hosts) = (machines.Count, containers.Count, Groups.Sum(g => g.Hosts.Count));
        if (View == VirtualizationView.Hosts)
            return;

        var rows = View == VirtualizationView.Containers ? containers : machines;
        Choices = [.. rows.Select(r => r.On).OfType<Device>().DistinctBy(d => d.Id).OrderBy(d => Labels.SortKey(d.Name), StringComparer.CurrentCulture)];
        var found = rows.Where(r => On is null || r.On?.Id == On).Where(r => Running switch { true => r.IsRunning, false => r.IsOff, _ => true }).Where(Matches)
            .OrderBy(r => Labels.SortKey(r.Name), StringComparer.CurrentCulture).ThenBy(r => Labels.SortKey(r.On?.Name ?? r.Host?.Facts.Name ?? ""), StringComparer.CurrentCulture).ToList();
        (Found, Rows) = (found.Count, [.. found.Take(Most)]);
    }

    /// <summary>Swarm adds an id of 25 characters to the name, which the device goes without.</summary>
    private static bool IsNamed(string container, string? device) =>
        device is not null && (container == device || (container.Length == device.Length + 26 && container.StartsWith(device + ".", StringComparison.Ordinal)));

    /// <summary>Every word has to be found somewhere: in the device, the container, or the name of what it runs on.</summary>
    private bool Matches(Row row) => (Q ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
        (row.Device is { } device && Devices.DeviceSearch.Matches(device, word))
        || ((string?[])[row.Name, row.Container?.Image, row.Container?.Stack, row.Container?.Service, row.On?.Name, row.Host?.Facts.Name, .. row.Container?.Networks.Select(n => n.Ip?.ToString()) ?? []])
            .Any(text => text?.Contains(word, StringComparison.CurrentCultureIgnoreCase) == true));

    /// <summary>Clusters first. A server is listed when something runs on it, and also without that when it can: a node of a cluster, or a container host.</summary>
    private static List<Group> GroupsOf(Dictionary<Guid, Device> devices, ExposureReader.Result read, List<SourceRecord> records, List<Row> machines, List<Row> containers)
    {
        // Two sources can read the same cluster, through another node. Its own id tells, and a name alone doesn't.
        var clusters = records.Where(r => r.Facts.Cluster is not null).DistinctBy(r => r.DeviceId!.Value).ToDictionary(r => r.DeviceId!.Value, r => (Fact: r.Facts.Cluster!, Key: r.Facts.Cluster!.Id ?? $"{r.SourceId}/{r.Facts.Cluster.Name}"));
        var engines = read.Hosts.ToLookup(h => read.Exposures.DeviceOf(h)?.Device.Id);
        var (machinesOn, containersOn) = (machines.ToLookup(r => r.On?.Id), containers.ToLookup(r => r.On?.Id));
        var ids = clusters.Keys.Concat(engines.Select(e => e.Key).OfType<Guid>()).Concat(machines.Concat(containers).Select(r => r.On?.Id).OfType<Guid>()).Where(devices.ContainsKey).Distinct();
        List<HostRow> known = [.. ids.Select(id => new HostRow(devices[id], clusters.TryGetValue(id, out var cluster) ? cluster.Fact : null, [.. engines[id]], [.. machinesOn[id]], [.. containersOn[id]]))];
        var unknown = engines[null].Select(e => new HostRow(null, null, [e], [], [.. containers.Where(r => r.Host == e)]));

        static List<HostRow> Sorted(IEnumerable<HostRow> hosts) => [.. hosts.OrderBy(h => Labels.SortKey(h.Name), StringComparer.CurrentCulture)];
        var groups = known.Where(h => h.Cluster is not null).GroupBy(h => clusters[h.Device!.Id].Key).Select(g => new Group(g.First().Cluster, Sorted(g))).OrderBy(g => Labels.SortKey(g.Cluster!.Name), StringComparer.CurrentCulture).ToList();
        if (Sorted(known.Where(h => h.Cluster is null).Concat(unknown)) is { Count: > 0 } alone)
            groups.Add(new(null, alone));
        return groups;
    }
}
