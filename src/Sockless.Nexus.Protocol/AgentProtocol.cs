using System.Text.Json.Serialization;

namespace Sockless.Nexus.Protocol;

/// <summary>
/// What an agent and Nexus say to each other. An agent only reports: it is told how often, and which networks to look at. Next to it
/// run an updater, which is told a version, and a worker, which changes software and power in the few ways that <see cref="WorkOrder"/> has.
/// </summary>
public static class AgentProtocol
{
    public const string EnrolPath = "/api/agents/enrol", ReportPath = "/api/agents/report", UpdatePath = "/api/agents/update", WorkPath = "/api/agents/work", ProgressPath = "/api/agents/work/progress";
    public const int MaxReportBytes = 2 * 1024 * 1024;

    /// <summary>The largest network an agent scans: 1024 addresses.</summary>
    public const int MinScanPrefix = 22;
}

public sealed record EnrolRequest(string Token, string HostName, string System, string Version);

/// <param name="Credential">For this agent only. Nexus keeps no copy, only a hash.</param>
public sealed record EnrolResponse(string Credential);

public sealed record AgentReport
{
    public string Version { get; init; } = "";
    public string System { get; init; } = "";

    /// <summary>Null for a container that sees nothing of the machine it runs on.</summary>
    public HostReport? Host { get; init; }

    /// <summary>The IPv4 networks it is in itself. Only these can be scanned.</summary>
    public List<string> Networks { get; init; } = [];

    /// <summary>What the scan found. MAC and IP address belong together.</summary>
    public List<SeenAddress> Seen { get; init; } = [];

    /// <summary>What is connected to it with a cable for data, usually USB.</summary>
    public List<UpsReport> Ups { get; init; } = [];

    /// <summary>Null on a machine without backup software that the agent may read.</summary>
    public BackupServerReport? Backups { get; init; }

    /// <summary>Null when it could not be read, and when Nexus has it already: then only the hash is sent.</summary>
    public SoftwareReport? Software { get; init; }
    public string? SoftwareHash { get; init; }

    /// <summary>What could not be read, so that nothing counts as gone.</summary>
    public List<string> Problems { get; init; } = [];

    /// <summary>What is worth knowing, but leaves nothing out.</summary>
    public List<string> Notes { get; init; } = [];
}

public enum HostForm { Unknown, Server, Computer, VirtualMachine }

public sealed record HostReport
{
    public string Name { get; init; } = "";
    public HostForm Form { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? SerialNumber { get; init; }
    public Guid? SystemId { get; init; }
    public string? Software { get; init; }
    public string? Processor { get; init; }
    public int? Cores { get; init; }
    public long? MemoryBytes { get; init; }
    public List<DiskReport> Disks { get; init; } = [];
    public List<InterfaceReport> Interfaces { get; init; } = [];
}

public sealed record DiskReport(string Name, string? Model, string? SerialNumber, long SizeBytes, bool? IsSolidState);

public enum InterfaceForm { Physical, Virtual, Wireless }

public sealed record InterfaceReport(string Name)
{
    public string? Mac { get; init; }
    public InterfaceForm Form { get; init; }
    public bool IsUp { get; init; }
    public int? SpeedMbps { get; init; }
    public List<string> Addresses { get; init; } = [];

    /// <summary>What says over LLDP that it is on the other end.</summary>
    public List<NeighbourReport> Neighbours { get; init; } = [];
}

public sealed record NeighbourReport(string? Chassis, string? Port, string? PortDescription, string? Name);

public sealed record SeenAddress(string Mac, string Ip);

/// <param name="ScanNetworks">Chosen by an Admin from the networks the agent is in. The agent refuses any other.</param>
public sealed record ReportResponse(int IntervalMinutes, List<string> ScanNetworks)
{
    /// <summary>Of the software that Nexus knows this machine has. The agent leaves it out while it stays the same.</summary>
    public string? SoftwareHash { get; init; }
}

/// <summary>From the updater, which runs apart from the agent.</summary>
/// <param name="Problem">Why the last update failed, for people.</param>
public sealed record UpdateRequest(string Version, string System, string? Problem);

/// <param name="Version">What to install: the version of Nexus itself. Null when there is nothing to do.</param>
public sealed record UpdateResponse(string? Version);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(EnrolRequest))]
[JsonSerializable(typeof(EnrolResponse))]
[JsonSerializable(typeof(AgentReport))]
[JsonSerializable(typeof(BackupServerReport))]
[JsonSerializable(typeof(ReportResponse))]
[JsonSerializable(typeof(UpdateRequest))]
[JsonSerializable(typeof(UpdateResponse))]
[JsonSerializable(typeof(SoftwareReport))]
[JsonSerializable(typeof(WorkRequest))]
[JsonSerializable(typeof(WorkResponse))]
[JsonSerializable(typeof(WorkProgress))]
public sealed partial class ProtocolJson : JsonSerializerContext;
