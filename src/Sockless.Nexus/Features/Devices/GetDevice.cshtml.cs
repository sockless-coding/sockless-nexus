using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Devices;

/// <summary>One device. Everyone may look; the handlers that change something check for more.</summary>
[Authorize(Capabilities.View)]
public sealed partial class GetDeviceModel(NexusDbContext db, TopologyReader topology, ExposureReader exposures, DeviceChanger changer, BackupReader backups) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }

    public Device Device { get; private set; } = null!;
    public Device? Parent { get; private set; }
    public List<Device> Children { get; private set; } = [];
    public string? LocationPath { get; private set; }

    /// <summary>What every source says about it, the most trusted first.</summary>
    public List<(SourceRecord Record, Source Source)> Records { get; private set; } = [];

    public HardwareFact? Hardware => HardwareFact.Combine(Records.Select(r => r.Record.Facts.Hardware).OfType<HardwareFact>());
    public HomeAssistantFact? HomeAssistant => Records.Select(r => r.Record.Facts.HomeAssistant).FirstOrDefault(h => h is not null);

    /// <param name="ReadBy">The machine that it is connected to.</param>
    /// <param name="Rule">Which machines shut down with it. Null when nobody said so.</param>
    public sealed record UpsCard(Guid Id, UpsFact Facts, DateTimeOffset At, Device? ReadBy, BatteryRule? Rule);
    public UpsCard? Ups { get; private set; }

    /// <summary>What there is of it on backup servers. Null for a device of which nobody can know that.</summary>
    public (List<BackupReader.Entry> Entries, bool IsWithout, int Days)? Backups { get; private set; }
    public BackupServerFact? BackupServer => Records.Select(r => r.Record.Facts.BackupServer).FirstOrDefault(b => b is not null);

    public (MeterFact Facts, DateTimeOffset At)? Meter => Records.Where(r => r.Record.Facts.Meter is not null).Select(r => ((MeterFact, DateTimeOffset)?)(r.Record.Facts.Meter!, r.Record.LastSeenAt)).FirstOrDefault();

    public ZigbeeFact? Zigbee => Records.Select(r => r.Record.Facts.Zigbee).FirstOrDefault(z => z is not null);

    /// <summary>The router that it went through when somebody last asked. Null for a router, and when nobody asked.</summary>
    public (Device Router, DateTimeOffset At)? ZigbeeWay { get; private set; }

    /// <summary>More than one when it has several radios for Zigbee.</summary>
    public ThreadFact? Thread => Records.Select(r => r.Record.Facts.Thread).FirstOrDefault(t => t is not null);
    public IEnumerable<ZigbeeNetworkFact> ZigbeeNetworks => Records.Select(r => r.Record.Facts.ZigbeeNetwork).OfType<ZigbeeNetworkFact>();
    public List<RadioFact> Radios => [.. Records.SelectMany(r => r.Record.Facts.Radios)];

    /// <summary>A switch has ports. For other devices they are interfaces like any other, unless something is known that only ports have.</summary>
    public bool ShowsPorts => Device.Kind is DeviceKind.Switch or DeviceKind.PatchPanel or DeviceKind.WallOutlet || Device.Interfaces.Exists(i => i.Kind == InterfaceKind.Physical && (i.UntaggedVlan is not null || i.TaggedVlans.Count > 0 || i.Poe is not null || i.IsUp is not null));
    public IEnumerable<NetworkInterface> Ports => Device.Interfaces.Where(i => ShowsPorts && i.Kind == InterfaceKind.Physical).OrderBy(i => Labels.SortKey(i.Name), StringComparer.Ordinal);
    public IEnumerable<NetworkInterface> Interfaces => Device.Interfaces.Where(i => !ShowsPorts || i.Kind != InterfaceKind.Physical).OrderBy(i => Labels.SortKey(i.Name), StringComparer.Ordinal);

    public Sightings Sightings { get; private set; } = null!;
    private List<Network> _networks = [];

    /// <summary>The smallest network that an address is in.</summary>
    public Network? NetworkOf(InterfaceAddress address) => _networks.Where(n => n.Contains(address.Ip)).MaxBy(n => n.Prefix!.Value.PrefixLength);

    /// <summary>What it is plugged into, and for a switch what is plugged into it.</summary>
    public List<Connection> Connections { get; private set; } = [];

    /// <summary>Seen somewhere else than a person entered.</summary>
    public Connection? Contradiction { get; private set; }
    public ProtectedPaths Protected { get; private set; } = null!;
    public TopologyReader.Result Topology { get; private set; } = null!;
    public string NameOf(Guid device) => Topology.Devices[device].Name;
    public string? PortOf(LinkEnd end) => Topology.Devices[end.DeviceId].Interfaces.Find(i => i.Id == end.InterfaceId)?.Name;
    public IEnumerable<Connection> On(NetworkInterface port) => Topology.Topology.On(Id, port.Id);
    public bool IsConnectedByHand => Connections.Exists(c => c.Origin == LinkOrigin.Entered && c.Device.DeviceId == Id);

    /// <summary>The number on the front, or the whole name when that isn't enough.</summary>
    public string ShortName(NetworkInterface port) =>
        ((Regex[])[LastNumber(), Numbers()]).Where(r => r.IsMatch(port.Name) && Ports.Count(p => r.Match(p.Name).Value == r.Match(port.Name).Value) == 1).Select(r => r.Match(port.Name).Value).FirstOrDefault(port.Name);

    [GeneratedRegex(@"\d+$")]
    private static partial Regex LastNumber();

    [GeneratedRegex(@"[\d/]+$")]
    private static partial Regex Numbers();

    /// <summary>The container engines on it, and the sites that lead to their containers.</summary>
    public List<ContainerHost> ContainerHosts { get; private set; } = [];
    public ILookup<string, Site> ContainerSites { get; private set; } = null!;

    /// <summary>What can be reached here through a reverse proxy.</summary>
    /// <summary>The agent that knows its programs, for who may see them.</summary>
    public Guid? SoftwareOf { get; private set; }
    /// <summary>What its source says, when it has no agent. Also only for who may see software.</summary>
    public UpdateReader.Entry? Updates { get; private set; }
    public List<ExposureReader.Entry> Exposed { get; private set; } = [];
    public bool IsExposedByAddress => Exposed.Exists(e => e.Destination!.IsByAddress);

    public Cabling Cabling { get; private set; } = null!;
    public (Rack Rack, RackItem Item)? RackPlace { get; private set; }

    /// <summary>On a map, itself or with its rack or host.</summary>
    public (FloorMap Map, MapPin Pin)? MapPlace { get; private set; }

    /// <summary>What Nexus changed here lately.</summary>
    public List<Change> Changes { get; private set; } = [];
    public List<HistoryEvent> Events { get; private set; } = [];
    public bool CanReserve { get; private set; }
    public bool CanChangeGuest { get; private set; }
    public bool CanRestart { get; private set; }
    public bool CanSwitchMachine { get; private set; }

    /// <summary>What can be turned on and off here, by this person.</summary>
    public List<SwitchLink> Switches { get; private set; } = [];

    /// <summary>By its agent.</summary>
    public bool CanShutDown { get; private set; }
    public bool CanWake { get; private set; }
    private HashSet<Guid> _portSources = [], _powerSources = [];
    public bool CanChange(NetworkInterface port) => port.SourceId is { } source && (_portSources.Contains(source) || (port.Poe is Poe.On or Poe.Delivering && _powerSources.Contains(source)));

    private Dictionary<int, string> _vlans = [];
    public string Vlan(int id) => _vlans.TryGetValue(id, out var name) ? $"{id} {name}" : $"{id}";

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).FirstOrDefaultAsync(d => d.Id == Id, ct) is not { } device)
            return NotFound();
        Device = device;
        Parent = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == device.HostId, ct);
        Children = [.. (await db.Devices.AsNoTracking().Where(d => d.ParentId == Id || (d.ParentId == null && d.DiscoveredParentId == Id)).ToListAsync(ct)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
        LocationPath = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct)).Path(device.LocationId);
        var sources = await db.Sources.AsNoTracking().ToDictionaryAsync(s => s.Id, ct);
        Records = [.. (await db.Records.AsNoTracking().Where(r => r.DeviceId == Id).ToListAsync(ct)).OrderBy(r => r.MissingSince is not null).ThenBy(r => Source.Rank(sources[r.SourceId].Kind)).Select(r => (r, sources[r.SourceId]))];

        Topology = await topology.ReadAsync(ct);
        Protected = await topology.ProtectAsync(Topology, ct);
        Sightings = new(Topology.Records, sources.Values, DateTimeOffset.UtcNow);
        _networks = await db.Networks.AsNoTracking().ToListAsync(ct);
        if (Records.Select(r => r.Record).FirstOrDefault(r => r is { MissingSince: null, Facts.Zigbee: not null }) is { } zigbee
            && await db.ZigbeeMeshes.AsNoTracking().FirstOrDefaultAsync(m => m.SourceId == zigbee.SourceId && m.ReadAt != null, ct) is { } mesh && mesh.Facts.WayOf(zigbee.Key) is { } way
            && Topology.Records.Find(r => r.SourceId == zigbee.SourceId && r.Key == way.Router)?.DeviceId is { } router)
            ZigbeeWay = (Topology.Devices[router], mesh.ReadAt!.Value);
        if (Records.Find(r => r.Record.Facts.Ups is not null).Record is { } ups)
            Ups = new(Id, ups.Facts.Ups!, ups.LastSeenAt, Topology.Records.Find(r => r.SourceId == ups.SourceId && r.Key == "host")?.DeviceId is { } reader ? Topology.Devices.GetValueOrDefault(reader) : null,
                await db.BatteryRules.AsNoTracking().FirstOrDefaultAsync(r => r.DeviceId == Id, ct));
        if (Device.Kind is DeviceKind.VirtualMachine or DeviceKind.Container && await backups.ReadAsync(ct) is { Servers.Count: > 0 } all && (all.Entries.FindAll(e => e.Machine?.Id == Id), all.Without.Exists(d => d.Id == Id)) is var (entries, isWithout) && (entries.Count > 0 || isWithout))
            Backups = (entries, isWithout, all.Days);
        // A virtual machine is where its host is, and says so under "Runs on".
        Connections = [.. Topology.Topology.Of(Id)];
        Contradiction = Topology.Topology.Contradiction(Id);
        var read = await exposures.ReadAsync(Topology.Devices.Values, ct);
        ContainerHosts = [.. read.Hosts.Where(h => h.MissingSince is null && read.Exposures.DeviceOf(h)?.Device.Id == Id)];
        if (User.Can(Capabilities.RunCollections))
        {
            Updates = (await db.ReadUpdatesAsync(DateTimeOffset.UtcNow, ct, Id)).FirstOrDefault();
            SoftwareOf = await db.Records.Where(r => r.DeviceId == Id && r.Key == "host" && db.Machines.Any(m => m.SourceId == r.SourceId)).Select(r => (Guid?)r.SourceId).FirstOrDefaultAsync(ct);
        }
        Exposed = [.. read.Sites.SelectMany(read.Entries).Where(e => e.Destination?.Device?.Id == Id)];
        ContainerSites = Exposed.Where(e => e.Destination!.Container is not null).ToLookup(e => e.Destination!.Container!.Name, e => e.Site);
        Cabling = new(Topology.Devices, await db.Cables.AsNoTracking().ToListAsync(ct));
        if (await db.Racks.AsNoTracking().Include(r => r.Items).FirstOrDefaultAsync(r => r.Items.Any(i => i.DeviceId == Id), ct) is { } rack)
            RackPlace = (rack, rack.Items.First(i => i.DeviceId == Id));
        var host = Topology.Topology.HostOf(Id);
        var racks = await db.Racks.AsNoTracking().Include(r => r.Items).Where(r => r.Items.Any(i => i.DeviceId == host)).ToListAsync(ct);
        MapPlace = new Places(await db.FloorMaps.AsNoTracking().Include(m => m.Pins).ToListAsync(ct), racks).Find(host);
        Changes = await db.Changes.AsNoTracking().Where(c => c.DeviceId == Id && c.Outcome != ChangeOutcome.Proposed).OrderByDescending(c => c.StartedAt).Take(5).ToListAsync(ct);
        Events = await db.Events.AsNoTracking().Where(e => e.DeviceId == Id && e.Kind != EventKind.Changed).OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(5).ToListAsync(ct);
        if (User.Can(Capabilities.SwitchDevices) && Device is { IsSmartHome: true, Status: not DeviceStatus.Retired })
            Switches = [.. (await db.SwitchLinks.AsNoTracking().Where(l => l.DeviceId == Id).ToListAsync(ct)).Where(l => sources[l.SourceId] is { Enabled: true, ChangesEnabled: true }).OrderBy(l => l.Part)];
        if (User.Can(Capabilities.ChangeDevices))
        {
            CanReserve = Device.Interfaces.Exists(i => i.Mac is not null) && changer.Able(sources.Values, new SetReservation("", "", null)).Any();
            _powerSources = [.. changer.Able(sources.Values, new PowerCyclePort("", "")).Select(s => s.Id)];
            CanChangeGuest = changer.Find(sources.Values, Topology.Records, Id, key => new SetGuestPower(key, true)) is not null;
            CanSwitchMachine = changer.Find(sources.Values, Topology.Records, Id, key => new SetMachinePower(key, MachinePower.On)) is not null;
            CanRestart = Device.Kind == DeviceKind.AccessPoint && changer.Find(sources.Values, Topology.Records, Id, key => new RestartAccessPoint(key)) is not null;
            CanShutDown = SoftwareOf is { } agent && sources[agent] is { Enabled: true, ChangesEnabled: true };
            // Which of them is in the right network is said on the page itself.
            CanWake = SoftwareChanger.CanBeWoken(Device) && await db.Agents.AnyAsync(a => a.KnowsPower && a.SourceId != SoftwareOf && db.Sources.Any(s => s.Id == a.SourceId && s.Enabled && s.ChangesEnabled), ct);
            _portSources = [.. changer.Able(sources.Values, new SetPortDescription("", null)).Select(s => s.Id)];
        }
        // The names that the device itself uses, then those of the networks.
        _vlans = Records.SelectMany(r => r.Record.Facts.Vlans.Select(v => (v.Id, v.Name)))
            .Concat(_networks.Where(n => n.VlanId is not null).Select(n => (n.VlanId!.Value, n.Name))).DistinctBy(v => v.Item1).ToDictionary();
        return Page();
    }

    public async Task<IActionResult> OnPostKnownAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.EditInventory))
            return Forbid();
        if (await db.Devices.FirstOrDefaultAsync(d => d.Id == Id, ct) is not { } device)
            return NotFound();
        if (device.NewSince is not null)
        {
            device.NewSince = null;
            db.Record(User, "device.known", device.Name, null, null);
            await db.SaveChangesAsync(ct);
        }
        return Redirect($"/devices/{Id}");
    }

    public Task<IActionResult> OnPostRetireAsync(CancellationToken ct) => SetStatusAsync(DeviceStatus.Retired, "device.retired", ct);
    public Task<IActionResult> OnPostRestoreAsync(CancellationToken ct) => SetStatusAsync(DeviceStatus.Active, "device.restored", ct);

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.EditInventory))
            return Forbid();
        if (await db.Devices.FirstOrDefaultAsync(d => d.Id == Id, ct) is not { } device)
            return NotFound();
        db.Devices.Remove(device);
        db.Record(User, "device.deleted", device.Name, device.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        this.Notify($"{device.Name} was deleted.");
        return Redirect("/devices");
    }

    private async Task<IActionResult> SetStatusAsync(DeviceStatus status, string action, CancellationToken ct)
    {
        if (!User.Can(Capabilities.EditInventory))
            return Forbid();
        if (await db.Devices.FirstOrDefaultAsync(d => d.Id == Id, ct) is not { } device)
            return NotFound();
        var before = device.Snapshot();
        (device.Status, device.NewSince) = (status, null);
        db.Record(User, action, device.Name, before, device.Snapshot());
        await db.SaveChangesAsync(ct);
        return Redirect($"/devices/{Id}");
    }
}
