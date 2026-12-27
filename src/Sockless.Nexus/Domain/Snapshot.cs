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

    /// <summary>What could not be read, for people. Anything in here makes the snapshot partial.</summary>
    public List<string> Problems { get; } = [];

    /// <summary>What is worth knowing, but leaves nothing out.</summary>
    public List<string> Notes { get; } = [];
    public bool IsComplete => Problems.Count == 0;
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

    /// <summary>Key of the device it runs on, in the same source.</summary>
    public string? ParentKey { get; init; }
    public List<InterfaceFact> Interfaces { get; init; } = [];
}

public sealed record InterfaceFact(string? Name)
{
    public PhysicalAddress? Mac { get; init; }

    /// <summary>The source gives out this MAC itself, so it is a real identity even when it looks made up.</summary>
    public bool MacIsAssigned { get; init; }
    public InterfaceKind Kind { get; init; }
    public int? SpeedMbps { get; init; }
    public List<AddressFact> Addresses { get; init; } = [];
}

public sealed record AddressFact(IPAddress Ip, Assignment Assignment = Assignment.Unknown, DateTimeOffset? LastSeenAt = null);

public sealed record NetworkFact(IPNetwork Prefix, string Name)
{
    public int? VlanId { get; init; }
    public IPAddress? Gateway { get; init; }
}
