using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Domain;

/// <summary>What is known about the software of a machine with an agent, apart from the list itself.</summary>
public sealed class MachineSoftware
{
    public Guid SourceId { get; init; }

    /// <summary>In the words of the agent. It leaves the list out as long as this stays the same.</summary>
    public string Hash { get; set; } = "";

    /// <summary>Such as debian, ubuntu or windows.</summary>
    public string System { get; set; } = "";
    public string Release { get; set; } = "";
    public bool IsServer { get; set; }

    /// <summary>When the machine itself last looked for updates.</summary>
    public DateTimeOffset? CheckedAt { get; set; }
    public bool RestartNeeded { get; set; }

    /// <summary>What may keep software from being updated. Null when its agent doesn't look for that.</summary>
    public List<SoftwareTrouble>? Troubles { get; set; }
    public DateTimeOffset ReadAt { get; set; }
}

/// <summary>Something that is installed on a machine, or an update that Windows offers.</summary>
public sealed class SoftwareItem
{
    public long Id { get; private set; }
    public Guid SourceId { get; init; }
    public string ItemId { get; init; } = "";
    public SoftwareForm Form { get; init; }
    public string Name { get; set; } = "";
    public string? Version { get; set; }
    public string? Source { get; set; }
    public string? SourceVersion { get; set; }
    public string? Available { get; set; }
    public bool IsSecurity { get; set; }
    public bool IsManaged { get; set; }

    /// <summary>The account that it is installed for. Null when that is the whole machine, or not known. Not for the history, which more people can read.</summary>
    public string? User { get; set; }

    /// <summary>For whom an app from the Store can be removed. Null when the machine can't do that. Not for the history either.</summary>
    public List<SoftwareOwner>? Owners { get; set; }
}

/// <summary>
/// Asked: the machine works out a preview. Planned: it waits for a person. Confirmed: it waits for the machine. Partial: some of it was
/// done. Unknown: it was cut off, and nobody knows.
/// </summary>
public enum JobState { Asked, Planned, Confirmed, Running, Applied, Partial, Failed, Unknown, Cancelled }

/// <summary>A change of the software of one machine, from its preview to its outcome.</summary>
public sealed class SoftwareJob
{
    /// <summary>After this, what a preview showed is too old, and what was confirmed doesn't start any more.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid? SourceId { get; init; }
    public Guid? DeviceId { get; set; }

    /// <summary>The same for all machines that were asked at once. Null when it was asked of one.</summary>
    public Guid? BatchId { get; init; }

    /// <summary>Its name at that time.</summary>
    public string Machine { get; init; } = "";
    public WorkAction Action { get; init; }
    public List<WorkTarget> Targets { get; init; } = [];
    public bool SecurityOnly { get; init; }
    public bool MayRestart { get; init; }

    /// <summary>Only for <see cref="WorkAction.Wake"/>: what the machine wakes. Then the device of this job is that one, and not the machine.</summary>
    public WakeTarget? Wake { get; init; }

    /// <summary>The rule that started it. Null when a person did.</summary>
    public Guid? RuleId { get; set; }

    /// <summary>The rule of a UPS that started it. Then <see cref="WindowStart"/> is when the battery ran low.</summary>
    public Guid? BatteryRuleId { get; set; }
    public DateTimeOffset? WindowStart { get; init; }
    public DateTimeOffset? Until { get; set; }

    /// <summary>A person, or for a rule the one who confirmed it.</summary>
    public string By { get; init; } = "";
    public JobState State { get; set; }
    public List<PlannedChange> Changes { get; set; } = [];
    public List<string> Notes { get; set; } = [];
    public string? Message { get; set; }
    public bool Restarted { get; set; }
    public DateTimeOffset AskedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? PlannedAt { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }

    public bool IsOpen => State is JobState.Asked or JobState.Planned or JobState.Confirmed or JobState.Running;

    /// <summary>Somebody can lose something by it, for a while or for good.</summary>
    public bool IsDanger => StopsMachine || Changes.Exists(c => c.To is null);

    /// <summary>It goes off, for a while or until somebody turns it on. Then nothing that Nexus or an Admin needs may be in it.</summary>
    public bool StopsMachine => MayRestart || IsPowerOff(Action);
    public static bool IsPowerOff(WorkAction action) => action is WorkAction.Restart or WorkAction.ShutDown;

    /// <summary>What it is done to: the machine, or the device that it wakes.</summary>
    public string Subject => Action == WorkAction.Wake && Changes is [var woken, ..] ? woken.Name : Machine;

    /// <summary>What was asked of several machines at once.</summary>
    public static string SummaryOf(IReadOnlyList<SoftwareJob> jobs)
    {
        if (jobs is [var one])
            return one.Summary;
        var where = $"{jobs.Count} machines";
        var programs = jobs.SelectMany(j => j.Targets.Select(t => (t.Form, t.Id, Name: j.NameOf(t)))).DistinctBy(p => (p.Form, p.Id)).Select(p => p.Name).ToList();
        return jobs[0].Action switch
        {
            WorkAction.Restart => $"Restart {where}",
            WorkAction.ShutDown => $"Shut down {where}",
            WorkAction.UpdateAll => jobs[0].SecurityOnly ? $"Install security updates on {where}" : $"Install all updates on {where}",
            _ => $"Update {(programs.Count > 3 ? $"{programs.Count} programs" : string.Join(", ", programs))} on {where}",
        };
    }

    public string Summary => Action switch
    {
        WorkAction.Install => $"Install {Names} on {Machine}",
        WorkAction.Update => $"Update {Names} on {Machine}",
        WorkAction.Remove => $"Remove {Names} from {Machine}{(Changes is [{ User: { } user }, ..] && Changes.TrueForAll(c => c.User == user) ? $", only for {user}" : "")}",
        WorkAction.Restart => $"Restart {Machine}",
        WorkAction.ShutDown => $"Shut down {Machine}",
        WorkAction.Wake => $"Wake {Subject}",
        WorkAction.Check => $"Look for problems on {Machine}",
        _ => SecurityOnly ? $"Install security updates on {Machine}" : $"Install all updates on {Machine}",
    };

    private string Names => Targets.Count > 3 ? $"{Targets.Count} programs" : string.Join(", ", Targets.Select(NameOf));

    private string NameOf(WorkTarget target) => Changes.Find(c => c.Id == target.Id)?.Name ?? target.Form switch
    {
        SoftwareForm.SystemUpdate => "an update of Windows",
        SoftwareForm.StoreApp => "an app from the Store",
        SoftwareForm.UserApplication => OfUser,
        _ => target.Id,
    };

    private const string OfUser = "a program of one user";

    /// <summary>For the history and alerts. More people read those than may know what one user has.</summary>
    public string PublicSummary => Targets.Exists(t => t.Form == SoftwareForm.UserApplication) ? $"{(Action == WorkAction.Remove ? "Remove" : "Update")} {(Targets.Count == 1 ? OfUser : $"{Targets.Count} programs")} {(Action == WorkAction.Remove ? "from" : "on")} {Machine}"
        : Action == WorkAction.Remove ? $"Remove {Names} from {Machine}" : Summary;
}

/// <summary>What a machine said while it was at work on a job, for people to read. Apart from the job, because lists of those don't need it.</summary>
public sealed class SoftwareLog
{
    /// <summary>Only the end is kept.</summary>
    public const int MaxLines = 500;

    public Guid JobId { get; init; }
    public List<string> Lines { get; set; } = [];

    public void Add(IEnumerable<string> lines) => Lines = [.. Lines.Concat(lines).TakeLast(MaxLines)];
}

/// <summary>
/// When machines install updates by themselves. Only updates: installing and removing always takes a person. It does nothing until an
/// Admin confirmed it, and any change to it takes that back.
/// </summary>
public sealed class UpdateRule
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public string Name { get; set; } = "";

    /// <summary>The agents of the machines.</summary>
    public List<Guid> Machines { get; set; } = [];
    public bool SecurityOnly { get; set; } = true;
    public List<DayOfWeek> Days { get; set; } = [];

    /// <summary>By the clock of each machine.</summary>
    public TimeOnly StartsAt { get; set; } = new(3, 0);
    public int Hours { get; set; } = 2;
    public bool MayRestart { get; set; }
    public string? ConfirmedBy { get; set; }

    /// <summary>Null while it is off.</summary>
    public DateTimeOffset? ConfirmedAt { get; set; }

    /// <summary>The start of the window that this moment is in, or null.</summary>
    /// <param name="local">With the offset of the machine.</param>
    public DateTimeOffset? WindowAt(DateTimeOffset local)
    {
        foreach (var day in (DateOnly[])[DateOnly.FromDateTime(local.DateTime), DateOnly.FromDateTime(local.DateTime).AddDays(-1)]) // it may have started before midnight
            if (Days.Contains(day.DayOfWeek) && new DateTimeOffset(day.ToDateTime(StartsAt), local.Offset) is var start && start <= local && local < start.AddHours(Hours))
                return start.ToUniversalTime();
        return null;
    }

    public object Snapshot() => new { Name, Machines = Machines.Count, SecurityOnly, Days = Days.Select(d => d.ToString()).ToArray(), StartsAt = StartsAt.ToString("HH:mm"), Hours, MayRestart };
}
