namespace Sockless.Nexus.Domain;

/// <summary>What a backup server says about its stores, its jobs and what is in its backups.</summary>
public sealed record BackupServerFact(string Product)
{
    /// <summary>When it was read, if that is not when its source was. An agent reports more often than it can read this.</summary>
    public DateTimeOffset? ReadAt { get; init; }
    public List<BackupStoreFact> Stores { get; init; } = [];
    public List<BackupJobFact> Jobs { get; init; } = [];
    public List<BackupItemFact> Items { get; init; } = [];

    /// <summary>
    /// A store that can't be read now says nothing about what is in it, and a job that runs now says nothing about how the last run
    /// ended. What was known of those stays.
    /// </summary>
    public BackupServerFact KeepFrom(BackupServerFact? before)
    {
        if (before is null)
            return this;
        var unread = Stores.Where(s => s.IsUnread).Select(s => s.Key).ToHashSet();
        var results = before.Jobs.ToDictionary(j => j.Key, j => j.Result);
        return this with
        {
            Items = [.. Items, .. before.Items.Where(i => i.StoreKey is not null && unread.Contains(i.StoreKey))],
            Jobs = [.. Jobs.Select(j => j is { IsRunning: true, Result: null } ? j with { Result = results.GetValueOrDefault(j.Key) } : j)],
        };
    }
}

/// <param name="Key">Its own name for it, which stays the same.</param>
public sealed record BackupStoreFact(string Key, StorageFact Space)
{
    /// <summary>It is there, but not what is in it. For example because its disk is not mounted.</summary>
    public bool IsUnread { get; init; }
}

/// <param name="Key">Its own name for it, which stays the same.</param>
/// <param name="What">What it does, such as "Verify".</param>
/// <param name="Result">How the last run ended. Null when there was none.</param>
public sealed record BackupJobFact(string Key, string Name, string What, StateFact? Result)
{
    public string? Store { get; init; }
    public bool IsRunning { get; init; }
    public bool IsDisabled { get; init; }
    public DateTimeOffset? LastRunAt { get; init; }
    public DateTimeOffset? NextRunAt { get; init; }
}

/// <summary>A machine, or something else, of which there are backups.</summary>
/// <param name="Key">Stays the same for the same thing in the same place.</param>
/// <param name="Name">For people. It never says which device this is.</param>
public sealed record BackupItemFact(string Key, string Name, string What)
{
    public string? StoreKey { get; init; }

    /// <summary>Where it is, for people.</summary>
    public string? Place { get; init; }

    /// <summary>
    /// The number of the virtual machine or container in Proxmox VE, in the form that <see cref="SourceRecord.Key"/> begins with there,
    /// such as "qemu/100".
    /// </summary>
    public string? Guest { get; init; }

    /// <summary>When the newest one that is complete was made. Null when there is none.</summary>
    public DateTimeOffset? LastAt { get; init; }

    /// <summary>How many there are.</summary>
    public int Count { get; init; }

    /// <summary>Whether they were checked, and what came out. Null when nobody did.</summary>
    public StateFact? State { get; init; }
}
