using System.Net;
using System.Net.NetworkInformation;

namespace Sockless.Nexus.Domain;

/// <summary>
/// Everything a source can see now. Only a complete one can say that something is missing: when anything could not be read, the
/// source has to say so in <see cref="Problems"/>.
/// </summary>
public sealed class Snapshot
{
    public List<DeviceFact> Devices { get; } = [];
    public List<NetworkFact> Networks { get; } = [];
    public List<SiteFact> Sites { get; } = [];
    public List<ContainerHostFact> ContainerHosts { get; } = [];
    public List<ImageScanFact> ImageScans { get; } = [];

    /// <summary>What could not be read, for people. Anything in here makes the snapshot partial.</summary>
    public List<string> Problems { get; } = [];

    /// <summary>What is worth knowing, but leaves nothing out.</summary>
    public List<string> Notes { get; } = [];
    public bool IsComplete => Problems.Count == 0;
    public int Count => ContainerHosts.Count > 0 ? ContainerHosts.Sum(h => h.Containers.Count) : Devices.Count + Sites.Count; // some containers are devices too

    /// <summary>What is in it, for people.</summary>
    public string Summary => Sites.Count > 0 ? $"{Sites.Count} sites" : ContainerHosts.Count > 0 ? $"{Count} containers on {ContainerHosts.Count} hosts" : $"{Devices.Count} devices{(Networks.Count > 0 ? $" and {Networks.Count} networks" : "")}";
}

/// <param name="Key">The source's own id for this device. The same key has to mean the same device forever.</param>
public sealed record DeviceFact(string Key)
{
    /// <summary>
    /// True when the source knows the device itself, such as a hypervisor its VMs. False when it only saw a network address, such as
    /// a firewall: then one device can show up several times.
    /// </summary>
    public bool IsWhole { get; init; }
    public string? Name { get; init; }
    public DeviceKind? Kind { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? SerialNumber { get; init; }
    public Guid? SystemId { get; init; }
    public string? Software { get; init; }

    /// <summary>For a virtual machine or container.</summary>
    public bool? IsRunning { get; init; }
    public List<string> Tags { get; init; } = [];

    /// <summary>Key of the device it runs on, in the same source. For a container, <see cref="ContainerHost.ParentKey"/>.</summary>
    public string? ParentKey { get; init; }

    /// <summary>Key of the switch or access point it hangs off, in the same source. For a source that doesn't know the port.</summary>
    public string? UplinkKey { get; init; }
    public bool IsWireless { get; init; }

    /// <summary>The VLANs that a switch or access point knows, with the names it uses.</summary>
    public List<VlanFact> Vlans { get; init; } = [];
    public List<InterfaceFact> Interfaces { get; init; } = [];
    public HardwareFact? Hardware { get; init; }
    public HomeAssistantFact? HomeAssistant { get; init; }
    public UpsFact? Ups { get; init; }

    /// <summary>For an electricity meter.</summary>
    public MeterFact? Meter { get; init; }

    /// <summary>Updates that wait on it. Null for a source that never says anything about them.</summary>
    public UpdatesFact? Updates { get; init; }

    /// <summary>The system that it runs, when that has releases whose support ends.</summary>
    public SystemFact? System { get; init; }

    /// <summary>For a server that is in a cluster of hypervisors.</summary>
    public ClusterFact? Cluster { get; init; }

    /// <summary>For a server that keeps backups.</summary>
    public BackupServerFact? BackupServer { get; init; }

    /// <summary>For a device in a Zigbee network.</summary>
    public ZigbeeFact? Zigbee { get; init; }

    /// <summary>For a device in a Thread network.</summary>
    public ThreadFact? Thread { get; init; }

    /// <summary>For the coordinator of a Zigbee network.</summary>
    public ZigbeeNetworkFact? ZigbeeNetwork { get; init; }

    /// <summary>For a box with radios for Zigbee or Thread.</summary>
    public List<RadioFact> Radios { get; init; } = [];
}

/// <summary>Whether a source could say which updates wait. The best answer comes first.</summary>
public enum UpdateAnswer
{
    Known,

    /// <summary>It didn't work this time.</summary>
    Failed,

    /// <summary>It doesn't tell this account, or not in this version.</summary>
    NotTold,
}

/// <summary>The updates that wait on a device, as its source knows them. Not knowing is never the same as having none.</summary>
public sealed record UpdatesFact(UpdateAnswer Answer, List<WaitingUpdateFact> Waiting)
{
    /// <summary>When the device itself last looked for updates. Null when it doesn't say.</summary>
    public DateTimeOffset? CheckedAt { get; init; }

    /// <summary>Why it isn't known, for people.</summary>
    public string? Reason { get; init; }
    public bool IsKnown => Answer == UpdateAnswer.Known;
    public string Summary => Waiting.Count == 1 ? $"{Waiting[0].Name} has an update" : $"{Waiting.Count} updates";
}

/// <param name="Installed">Null for something that would be new.</param>
/// <param name="Available">Null when it only says that there is a newer one.</param>
public sealed record WaitingUpdateFact(string Name, string? Installed, string? Available);

/// <param name="System">One of <see cref="SystemRelease.Systems"/>.</param>
/// <param name="Release">As in <see cref="SystemRelease.Key"/>.</param>
public sealed record SystemFact(string System, string Release);

/// <summary>The cluster that a hypervisor is in.</summary>
/// <param name="Id">Its own id for itself. Null when it is too old to have one.</param>
/// <param name="HasQuorum">Enough nodes are online to decide something. Without that, no machine can be started or changed. Null when it doesn't say.</param>
/// <param name="IsOnline">Whether this node of it is. Null when it doesn't say.</param>
public sealed record ClusterFact(string? Id, string Name, bool? HasQuorum, bool? IsOnline);

public enum PowerFrom { Unknown, Mains, Battery, Bypass, Off }

/// <summary>How a UPS is doing.</summary>
/// <param name="Id">What the agent calls it, without its serial number.</param>
public sealed record UpsFact(string Id, PowerFrom Power)
{
    /// <summary>The machine that it is connected to can't read it at the moment. The rest is what it said before that.</summary>
    public bool IsLost { get; init; }
    public bool? IsCharging { get; init; }
    public bool IsBatteryLow { get; init; }
    public bool NeedsBattery { get; init; }
    public bool IsOverloaded { get; init; }
    public bool IsTesting { get; init; }
    public string? Alarm { get; init; }

    /// <summary>In percent, like the load.</summary>
    public int? Charge { get; init; }
    public int? Load { get; init; }

    /// <summary>How long the battery lasts, by its own estimate.</summary>
    public int? RuntimeSeconds { get; init; }
    public int? Watts { get; init; }
    public int? RatedWatts { get; init; }
    public int? RatedVoltAmperes { get; init; }
    public decimal? InputVolts { get; init; }
    public decimal? OutputVolts { get; init; }
    public decimal? BatteryVolts { get; init; }
    public int? Temperature { get; init; }

    public bool IsOnBattery => Power == PowerFrom.Battery && !IsTesting;
}

/// <summary>What an electricity meter said last. Only that is kept: what was used over time would tell when somebody is at home.</summary>
/// <param name="Watts">What is taken from the grid now. Below zero when more is given back.</param>
/// <param name="Phases">Empty for a meter that only knows the total.</param>
public sealed record MeterFact(int Watts, List<PhaseFact> Phases);

public sealed record PhaseFact(Phases Phase, int? Watts, decimal? Amperes, decimal? Volts);

public enum ZigbeeRole { Unknown, Router, EndDevice, GreenPower }

/// <summary>How a Zigbee device is doing. Not what it measures or switches: that would tell who is at home.</summary>
/// <param name="Address">Its IEEE address, such as 0x00124b0000000001. It is longer than a MAC address.</param>
public sealed record ZigbeeFact(string Address, ZigbeeRole Role)
{
    public const int NearlyEmpty = 10;

    /// <summary>What sort of thing it is, such as "Motion sensor".</summary>
    public string? What { get; init; }

    /// <summary>What a person wrote about it in Zigbee2MQTT.</summary>
    public string? Description { get; init; }

    /// <summary>From 0 to 255. What is good differs per coordinator.</summary>
    public int? Signal { get; init; }

    /// <summary>In percent.</summary>
    public int? Battery { get; init; }

    /// <summary>For one that only says whether its battery is low.</summary>
    public bool? IsBatteryLow { get; init; }
    public DateTimeOffset? LastHeardAt { get; init; }

    /// <summary>Null when nobody checks.</summary>
    public bool? IsOnline { get; init; }
    public bool HasUpdate { get; init; }

    /// <summary>A person turned it off in Zigbee2MQTT.</summary>
    public bool IsDisabled { get; init; }

    /// <summary>It didn't finish joining, so it may not work completely.</summary>
    public bool IsIncomplete { get; init; }

    public bool NeedsBattery(int limit = NearlyEmpty) => !IsDisabled && (Battery <= limit || IsBatteryLow == true);
    public bool IsOffline => !IsDisabled && IsOnline == false;
}

/// <param name="Sleeps">It has a battery, and only listens now and then. Null when it doesn't say.</param>
/// <param name="IsOnline">Null when nobody knows.</param>
public sealed record ThreadFact(string? Network, bool? Sleeps, bool? IsOnline);

public sealed record ZigbeeNetworkFact(string Version, int? Channel, string? PanId)
{
    /// <summary>Any new device can join now.</summary>
    public bool IsOpen { get; init; }
    public bool NeedsRestart { get; init; }

    /// <summary>The kind of radio, as Zigbee2MQTT calls it.</summary>
    public string? Coordinator { get; init; }
}

public enum RadioRole { Unknown, Unused, ZigbeeCoordinator, ZigbeeRouter, Thread, ZigbeeHub, ZWave }

/// <param name="Name">The chip.</param>
/// <param name="IsUsed">Whether something is connected to it over the network. Null when it doesn't say.</param>
public sealed record RadioFact(string Name, RadioRole Role, string? Firmware, int? Temperature, bool? IsUsed, DateTimeOffset? UsedSince);

/// <summary>What a Home Assistant says about itself.</summary>
public sealed record HomeAssistantFact(string Version, List<PartUpdateFact> Updates, List<IssueFact> Issues)
{
    /// <summary>The last automatic backup that worked. Null when there is none, or when it doesn't say.</summary>
    public DateTimeOffset? LastBackupAt { get; init; }
}

/// <param name="Key">Its own name for it, which stays the same.</param>
/// <param name="IsWaiting">Null when it doesn't know. An update that a person skipped isn't waiting.</param>
/// <param name="IsAutomatic">It installs this one by itself.</param>
public sealed record PartUpdateFact(string Key, string Name, string? Installed, string? Latest, bool? IsWaiting, bool IsAutomatic);

/// <param name="Key">Its own name for it, which stays the same.</param>
public sealed record IssueFact(string Key, string Title, StateFact Severity);

public sealed record HardwareFact(string? Processor, int? Cores, long? MemoryBytes, List<DiskFact> Disks)
{
    /// <summary>RAID groups, pools and volumes, of a NAS.</summary>
    public List<StorageFact> Storage { get; init; } = [];
    public List<PartFact> Fans { get; init; } = [];
    public List<PartFact> PowerSupplies { get; init; } = [];

    /// <summary>In degrees Celsius.</summary>
    public int? Temperature { get; init; }
    public int? ProcessorTemperature { get; init; }
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>What the BMC of a server measures and checks besides the fans and power supplies: temperatures, voltages, memory.</summary>
    public List<PartFact> Sensors { get; init; } = [];

    /// <summary>For a server with a BMC, which also answers when the server is off.</summary>
    public bool? IsOn { get; init; }
    public string? Bios { get; init; }
    public string? ManagementFirmware { get; init; }

    /// <summary>Everything that several sources say about the same machine. The first one that knows something wins.</summary>
    public static HardwareFact? Combine(IEnumerable<HardwareFact> all)
    {
        var known = all.ToList();
        if (known.Count < 2)
            return known.FirstOrDefault();
        T? First<T>(Func<HardwareFact, T?> pick) => known.Select(pick).FirstOrDefault(v => v is not null);
        List<T> FirstList<T>(Func<HardwareFact, List<T>> pick) => known.Select(pick).FirstOrDefault(l => l.Count > 0) ?? [];
        // One disk has one serial number, whoever says it. Without one, nobody can tell.
        var disks = known.SelectMany((h, from) => h.Disks.Select((d, at) => (Key: d.SerialNumber?.ToUpperInvariant() ?? $"{from}/{at}", Disk: d))).GroupBy(d => d.Key, d => d.Disk)
            .Select(g => g.First() with { State = g.Select(d => d.State).FirstOrDefault(s => s is not null), Temperature = g.Select(d => d.Temperature).FirstOrDefault(t => t is not null) });
        return new(First(h => h.Processor), First(h => h.Cores), First(h => h.MemoryBytes), [.. disks])
        {
            Storage = FirstList(h => h.Storage), Fans = FirstList(h => h.Fans), PowerSupplies = FirstList(h => h.PowerSupplies), Sensors = FirstList(h => h.Sensors), Temperature = First(h => h.Temperature),
            ProcessorTemperature = First(h => h.ProcessorTemperature), StartedAt = First(h => h.StartedAt), IsOn = First(h => h.IsOn), Bios = First(h => h.Bios), ManagementFirmware = First(h => h.ManagementFirmware),
        };
    }
}

public sealed record DiskFact(string Name, string? Model, string? SerialNumber, long SizeBytes, bool? IsSolidState)
{
    /// <summary>What the machine says about its health. Null when it says nothing.</summary>
    public StateFact? State { get; init; }
    public int? Temperature { get; init; }

    /// <summary>Waits for another disk to fail.</summary>
    public bool IsSpare { get; init; }
}

/// <summary>Unknown is for a state that Nexus has no meaning for. It is shown as it is, and gives no alert.</summary>
public enum Health { Unknown, Good, Busy, Warning, Failed }

public sealed record StateFact(string Text, Health Health)
{
    public bool IsProblem => Health is Health.Warning or Health.Failed;
}

/// <param name="Name">Stays the same, such as "Volume 1".</param>
/// <param name="Detail">The name that a person gave it, or its RAID level.</param>
public sealed record StorageFact(string Name, string? Detail, StateFact? State)
{
    public const int NearlyFull = 90;

    public long? SizeBytes { get; init; }

    /// <summary>Null for a RAID group, where it says nothing about files.</summary>
    public long? FreeBytes { get; init; }

    /// <summary>A pool that is given out completely is normal, so only a volume can be full.</summary>
    public bool IsVolume { get; init; }

    /// <summary>Rounded down, so that 100 means full.</summary>
    public int? UsedPercent => SizeBytes is > 0 and var size && FreeBytes is >= 0 and var free && free <= size ? (int)((size - free) * 100m / size) : null;
}

/// <summary>A fan, a power supply or a sensor.</summary>
public sealed record PartFact(string Name, StateFact? State, int? Rpm, int? Temperature)
{
    public decimal? Volts { get; init; }
}

public sealed record InterfaceFact(string? Name)
{
    /// <summary>What to call it when no source has a name for it.</summary>
    public string? SpareName { get; init; }
    public PhysicalAddress? Mac { get; init; }

    /// <summary>The source gives out this MAC itself, so it is a real identity even when it looks made up.</summary>
    public bool MacIsAssigned { get; init; }
    public InterfaceKind Kind { get; init; }
    public int? SpeedMbps { get; init; }
    public List<AddressFact> Addresses { get; init; } = [];

    /// <summary>For a router: the internet is on this side of it.</summary>
    public bool IsUpstream { get; init; }

    /// <summary>What a person wrote on the port in its switch.</summary>
    public string? Description { get; init; }
    public bool? IsEnabled { get; init; }
    public bool? IsUp { get; init; }
    public Poe? Poe { get; init; }

    /// <summary>The VLAN of traffic without a tag.</summary>
    public int? UntaggedVlan { get; init; }
    public List<int> TaggedVlans { get; init; } = [];

    /// <summary>What says over LLDP that it is on the other end.</summary>
    public List<NeighbourFact> Neighbours { get; init; } = [];

    /// <summary>
    /// What a computer hears over LLDP about where it is plugged in. Unlike <see cref="Neighbours"/>, which switches say, it is only
    /// shown: no way to anything leads through it.
    /// </summary>
    public List<NeighbourFact> PluggedInto { get; init; } = [];

    /// <summary>From the forwarding table: which addresses are somewhere behind this port. That does not make them devices.</summary>
    public List<SeenFact> Behind { get; init; } = [];
}

public sealed record VlanFact(int Id, string Name);

/// <param name="Chassis">How the neighbour names itself, usually by a MAC address.</param>
public sealed record NeighbourFact(string? Chassis, string? Port, string? PortDescription, string? Name);

public sealed record SeenFact(PhysicalAddress Mac, int? VlanId);

public sealed record AddressFact(IPAddress Ip, Assignment Assignment = Assignment.Unknown, DateTimeOffset? LastSeenAt = null);

public sealed record NetworkFact(IPNetwork Prefix, string Name)
{
    public int? VlanId { get; init; }
    public IPAddress? Gateway { get; init; }

    /// <summary>What its DHCP server gives out. Null when the source doesn't know, empty when there is none.</summary>
    public List<PoolFact>? Pools { get; init; }
}

public sealed record PoolFact(IPAddress First, IPAddress Last);
