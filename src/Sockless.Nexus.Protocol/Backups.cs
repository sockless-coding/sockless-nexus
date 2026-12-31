namespace Sockless.Nexus.Protocol;

public enum BackupResult { Unknown, Success, Warning, Failed }

/// <summary>What the backup software on the machine of the agent says about itself.</summary>
public sealed record BackupServerReport(string Product)
{
    public string? Version { get; init; }

    /// <summary>When it was asked. Null when that failed: then nothing else in here is known, and what Nexus knew stays.</summary>
    public DateTimeOffset? ReadAt { get; init; }
    public List<BackupStoreReport> Stores { get; init; } = [];
    public List<BackupJobReport> Jobs { get; init; } = [];
    public List<BackupItemReport> Items { get; init; } = [];
}

/// <param name="Id">Stays the same, whatever it is called.</param>
public sealed record BackupStoreReport(string Id, string Name)
{
    public string? Detail { get; init; }
    public long? SizeBytes { get; init; }
    public long? FreeBytes { get; init; }
    public bool? IsOnline { get; init; }
}

/// <param name="Id">Stays the same, whatever it is called.</param>
public sealed record BackupJobReport(string Id, string Name)
{
    public string? What { get; init; }

    /// <summary>Of the last run that ended.</summary>
    public BackupResult Result { get; init; }
    public bool IsRunning { get; init; }
    public bool IsDisabled { get; init; }
    public DateTimeOffset? LastRunAt { get; init; }
}

/// <summary>A machine, or something else, of which there are backups.</summary>
/// <param name="Id">Stays the same, whatever it is called.</param>
public sealed record BackupItemReport(string Id, string Name)
{
    public string? What { get; init; }
    public DateTimeOffset? LastAt { get; init; }
    public int Count { get; init; }

    /// <summary>The newest one can't be used.</summary>
    public bool IsDamaged { get; init; }
}
