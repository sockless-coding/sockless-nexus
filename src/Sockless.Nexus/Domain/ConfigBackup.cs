namespace Sockless.Nexus.Domain;

public enum ConfigFormat { PfSense, Junos }

/// <summary>A copy of the whole configuration of a device. Only made when it differs from the one before.</summary>
public sealed class ConfigBackup
{
    /// <summary>How many different ones are kept for each source.</summary>
    public const int Kept = 100;

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid SourceId { get; init; }
    public ConfigFormat Format { get; init; }
    public DateTimeOffset TakenAt { get; init; }

    /// <summary>The last time that it was still the same.</summary>
    public DateTimeOffset CheckedAt { get; set; }

    /// <summary>Compressed and encrypted, because it holds passwords and keys of the device.</summary>
    public required byte[] Content { get; init; }

    /// <summary>In characters, before that.</summary>
    public int Size { get; init; }

    /// <summary>What the device says about its last change.</summary>
    public string? Note { get; init; }

    /// <summary>Lines, against the copy before. Null for the first one.</summary>
    public int? Added { get; init; }
    public int? Removed { get; init; }
}
