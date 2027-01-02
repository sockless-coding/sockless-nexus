namespace Sockless.Nexus.Protocol;

/// <summary>Package: from the package manager of Linux. Application: a program on Windows. SystemUpdate: one that Windows Update offers.
/// StoreApp: an app from the Microsoft Store. UserApplication: a program on Windows that one user installed for themselves. Those two can
/// only be updated or removed, when somebody named them.</summary>
public enum SoftwareForm { Package, Application, SystemUpdate, StoreApp, UserApplication }

public sealed record SoftwareReport
{
    /// <summary>The ID of os-release, such as debian, or windows.</summary>
    public string System { get; init; } = "";

    /// <summary>The code name, such as bookworm. For Windows the build with its revision, such as 26100.4061.</summary>
    public string Release { get; init; } = "";

    /// <summary>Only for Windows, where both kinds share build numbers.</summary>
    public bool IsServer { get; init; }

    /// <summary>When the machine last looked for updates. Null when it doesn't know.</summary>
    public DateTimeOffset? CheckedAt { get; init; }
    public bool RestartNeeded { get; init; }
    public List<SoftwareItemReport> Items { get; init; } = [];

    /// <summary>What may keep software from being updated. Null when the machine didn't look.</summary>
    public List<SoftwareTrouble>? Troubles { get; init; }
}

/// <summary>
/// InstalledTwice: from the Store and as a program, or for everyone and for one user. OtherCopy: Windows refused one because of the other.
/// Broken: Windows says that an app is damaged. Failed: installing or updating an app went wrong. ServiceOff: a part of Windows that
/// updates need is disabled. Policy: a setting for managed machines forbids it. NoGamingServices: games from the Store need those.
/// NoStore: a user doesn't have the Store, but others do. DiskFull: hardly any room is left.
/// </summary>
public enum TroubleKind { InstalledTwice, OtherCopy, Broken, Failed, ServiceOff, Policy, NoGamingServices, NoStore, DiskFull }

/// <summary>What it means and what to do about it is up to Nexus, so that no machine can tell people what to do.</summary>
/// <param name="Subject">The app, service or policy.</param>
public sealed record SoftwareTrouble(TroubleKind Kind, string Subject)
{
    /// <summary>In the words of Windows, or which copies there are.</summary>
    public string? Detail { get; init; }

    /// <summary>The account that has it. Null when it is the whole machine, or not known.</summary>
    public string? User { get; init; }

    /// <summary>For <see cref="TroubleKind.Failed"/>, such as 0x80073D02.</summary>
    public string? Code { get; init; }
    public DateTimeOffset? LastAt { get; init; }
    public int Times { get; init; } = 1;
}

/// <param name="Id">What the package manager calls it. The name is for people.</param>
public sealed record SoftwareItemReport(string Id, string Name, SoftwareForm Form)
{
    /// <summary>Null for an update that isn't installed.</summary>
    public string? Version { get; init; }

    /// <summary>What it was built from. Vulnerabilities are listed by that.</summary>
    public string? Source { get; init; }
    public string? SourceVersion { get; init; }

    /// <summary>The version that an update would bring.</summary>
    public string? Available { get; init; }
    public bool IsSecurity { get; init; }

    /// <summary>The account that has it, for <see cref="SoftwareForm.UserApplication"/>.</summary>
    public string? User { get; init; }

    /// <summary>For <see cref="SoftwareForm.StoreApp"/>: for whom it can be removed. Null when the machine can't do that, or doesn't know.</summary>
    public List<SoftwareOwner>? Owners { get; init; }

    /// <summary>The machine can install, update or remove it by its id.</summary>
    public bool IsManaged { get; init; }
}

/// <summary>
/// ShutDown and Wake are only understood by a worker that says <see cref="WorkRequest.KnowsPower"/>, and Check by one that says
/// <see cref="WorkRequest.KnowsCheck"/>. Check only reads: the machine looks again at what it has and what is wrong, and has no preview.
/// </summary>
public enum WorkAction { Install, Update, Remove, UpdateAll, Restart, ShutDown, Wake, Check }
public enum WorkStep { Plan, Apply }

/// <summary>
/// What Nexus asks of the worker of an agent. There is no way to pass a command: an action, and ids that the package manager of the
/// machine has to know already.
/// </summary>
public sealed record WorkOrder(Guid Id, WorkStep Step, WorkAction Action)
{
    public List<WorkTarget> Targets { get; init; } = [];

    /// <summary>For <see cref="WorkAction.UpdateAll"/>.</summary>
    public bool SecurityOnly { get; init; }

    /// <summary>Only when an update needs it.</summary>
    public bool MayRestart { get; init; }

    /// <summary>What the preview showed. The worker refuses when it would do anything else now. Null for a rule, which nobody watches.</summary>
    public List<PlannedChange>? Expected { get; init; }

    /// <summary>After this, it doesn't start any more.</summary>
    public DateTimeOffset? Until { get; init; }

    /// <summary>Only for <see cref="WorkAction.Wake"/>.</summary>
    public WakeTarget? Wake { get; init; }
}

/// <summary>Another device, to be woken over the network. This is the only order that isn't about the machine itself.</summary>
/// <param name="Network">Where to send it. The worker refuses one that it isn't in.</param>
public sealed record WakeTarget(string Mac, string Network);

/// <param name="Id">To remove an app from the Store, this is <see cref="SoftwareOwner.IdOf"/>: it is only removed for one user.</param>
public sealed record WorkTarget(string Id, SoftwareForm Form);

/// <summary>Somebody who has an app from the Store. Each user has their own.</summary>
public sealed record SoftwareOwner(string Sid, string Account)
{
    public static string IdOf(string sid, string app) => $"{sid}|{app}";

    /// <summary>Null when it doesn't name a user.</summary>
    public static (string Sid, string App)? Read(string id) => id.Split('|') is [{ Length: > 0 } sid, { Length: > 0 } app] ? (sid, app) : null;
}

/// <param name="From">Null when it is not installed yet.</param>
/// <param name="To">Null when it is removed.</param>
public sealed record PlannedChange(string Id, string Name, SoftwareForm Form, string? From, string? To)
{
    public bool IsSecurity { get; init; }

    /// <summary>The account that has it, when it is only changed for one user.</summary>
    public string? User { get; init; }

    /// <summary>Instead of a version in a preview: the Store doesn't tell it before.</summary>
    public const string NewestInStore = "newest in the Store";
}

/// <summary>
/// Planned: nothing was done yet. Refused: nothing was changed. Partial: some of it was done, and reading back showed what.
/// Unknown: it was cut off halfway, such as by a power cut.
/// </summary>
public enum WorkOutcome { Planned, Refused, Applied, Partial, Unknown }

public sealed record WorkResult(Guid Id, WorkOutcome Outcome)
{
    public string? Message { get; init; }

    /// <summary>What it would do, or what it did.</summary>
    public List<PlannedChange> Changes { get; init; } = [];

    /// <summary>The machine restarts as soon as Nexus has heard this.</summary>
    public bool Restarting { get; init; }

    /// <summary>The same, but it stays off.</summary>
    public bool ShuttingDown { get; init; }
}

/// <param name="LocalTime">With the offset of the machine, because rules follow its clock.</param>
/// <param name="Result">Of the last order. Without one, no order was started.</param>
public sealed record WorkRequest(string Version, DateTimeOffset LocalTime, WorkResult? Result)
{
    /// <summary>After it changed something, so that nobody has to wait for the next report.</summary>
    public SoftwareReport? Software { get; init; }
    public string? SoftwareHash { get; init; }

    /// <summary>It can shut down and wake others. An older one can't even read such an order.</summary>
    public bool KnowsPower { get; init; }

    /// <summary>It can look again when somebody asks for that.</summary>
    public bool KnowsCheck { get; init; }
}

/// <param name="WaitSeconds">Ask again after this, because a person is looking at a preview. Null: there is nothing to do.</param>
public sealed record WorkResponse(WorkOrder? Order, int? WaitSeconds);

/// <summary>What the package manager said since the last time, while an order is at work. Only for people to read.</summary>
public sealed record WorkProgress(Guid Id, List<string> Lines)
{
    /// <summary>In one message.</summary>
    public const int MaxLines = 200;
}
