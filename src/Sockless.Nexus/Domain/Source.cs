namespace Sockless.Nexus.Domain;

public enum SourceKind { Proxmox, PfSense, UniFi, Juniper, Agent, Snmp, TpLink, Gate, Port, Qnap, HomeAssistant, Zigbee2Mqtt, Slzb, Redfish, IntelAmt, ProxmoxBackup, Veeam, SmartMeter }

/// <summary>A system that Nexus reads, or an agent that reports by itself.</summary>
public sealed class Source
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public string Name { get; set; } = "";
    public SourceKind Kind { get; init; }
    public string Address { get; set; } = "";

    /// <summary>What the kind asks for, such as a token. Encrypted, and only ever sent to <see cref="Address"/>.</summary>
    public string Fields { get; set; } = "";

    /// <summary>SHA-256 of the certificate or host key that an Admin accepted. Null when the certificate is valid by itself.</summary>
    public string? Pin { get; set; }
    public bool Enabled { get; set; }

    /// <summary>An Admin allowed changes to it. Off again when the address changes.</summary>
    public bool ChangesEnabled { get; set; }
    public int IntervalMinutes { get; set; } = 15;
    public DateTimeOffset NextRunAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Failed runs in a row. Each one doubles the wait.</summary>
    public int Failures { get; set; }

    /// <summary>From when a device that it adds is new. Before that, it only brings what was there already. Null until its first complete run.</summary>
    public DateTimeOffset? SettledAt { get; set; }

    public bool IsSettled(DateTimeOffset now) => now >= SettledAt;

    /// <summary>The last time it answered, it did so with another certificate or host key than the accepted one.</summary>
    public bool IsUntrusted { get; set; }

    /// <summary>An Admin allowed Nexus to keep copies of its whole configuration, with the secrets in it. Off again when the address changes.</summary>
    public bool BackupsEnabled { get; set; }
    public DateTimeOffset? NextBackupAt { get; set; }

    /// <summary>Why the last backup failed. Null when it didn't.</summary>
    public string? BackupProblem { get; set; }

    /// <summary>Failed backups in a row.</summary>
    public int BackupFailures { get; set; }

    public object Snapshot() => new { Name, Kind = Kind.ToString(), Address, Pin, Enabled, ChangesEnabled, BackupsEnabled, IntervalMinutes };

    public TimeSpan Wait() => TimeSpan.FromMinutes(Math.Max(IntervalMinutes, Math.Min(IntervalMinutes * Math.Pow(2, Math.Min(Failures, 10)), 240)));

    /// <summary>Whose word counts when sources differ, among those that know the device itself and then among those that only see it.</summary>
    public static int Rank(SourceKind kind) => kind switch
    {
        SourceKind.Proxmox => 1,
        SourceKind.Juniper => 2,
        SourceKind.Snmp => 3,
        SourceKind.TpLink => 4,
        SourceKind.PfSense => 5,
        SourceKind.UniFi => 6, // its names for clients are guesses, where a reservation has one that a person chose
        SourceKind.Qnap => 7,
        SourceKind.Slzb => 7, // knows the box itself, where Zigbee2MQTT only knows a radio in it
        SourceKind.Redfish or SourceKind.IntelAmt => 7,
        // Whoever has the machine can make its agent say anything. It may not overrule a system that an Admin connected.
        SourceKind.Agent => 8,
        _ => 9,
    };
}

public enum RunOutcome { Complete, Partial, Failed }

public sealed class CollectionRun
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid SourceId { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset EndedAt { get; init; }
    public RunOutcome Outcome { get; init; }

    /// <summary>How much it saw: devices, or for sources without any, sites and containers.</summary>
    public int Devices { get; init; }
    public string? Message { get; init; }
}

/// <summary>What a source last said about one device. Only that source writes it.</summary>
public sealed class SourceRecord
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid SourceId { get; init; }
    public string Key { get; init; } = "";
    public DeviceFact Facts { get; set; } = new("");
    public DateTimeOffset FirstSeenAt { get; init; }
    public DateTimeOffset LastSeenAt { get; set; }

    /// <summary>Since when complete snapshots have been without it.</summary>
    public DateTimeOffset? MissingSince { get; set; }

    /// <summary>Null while it waits in the review list.</summary>
    public Guid? DeviceId { get; set; }

    /// <summary>A person said which device it is. The rules don't touch it any more.</summary>
    public bool Pinned { get; set; }
}

/// <summary>A person said that these two are not the same device. Ordered, so that there is one row for each pair.</summary>
public sealed class Distinction
{
    public Guid FirstId { get; init; }
    public Guid SecondId { get; init; }

    public static Distinction Between(Guid a, Guid b) => a.CompareTo(b) < 0 ? new() { FirstId = a, SecondId = b } : new() { FirstId = b, SecondId = a };
}
