using System.Security.Cryptography;
using System.Text;

namespace Sockless.Nexus.Domain;

/// <summary>What to make of it when an agent stops reporting. Stored by name.</summary>
public enum SilenceRule { Learned, Always, Never }

/// <summary>A program on a machine that reports to Nexus by itself. What it says is stored as that of any other source.</summary>
public sealed class Agent
{
    public Guid SourceId { get; init; }

    /// <summary>Nexus can't show the credential again, because it doesn't have it.</summary>
    public string CredentialHash { get; init; } = "";
    public string Version { get; set; } = "";

    /// <summary>Such as linux-x64.</summary>
    public string System { get; set; } = "";
    public DateTimeOffset EnrolledAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastContactAt { get; set; }

    /// <summary>Null until the first report.</summary>
    public DateTimeOffset? LastReportAt { get; set; }

    /// <summary>What it says it is in.</summary>
    public List<string> Networks { get; set; } = [];

    /// <summary>What an Admin lets it scan.</summary>
    public List<string> ScanNetworks { get; set; } = [];

    /// <summary>Whether it is brought to the version of Nexus by itself. An Admin can turn that off.</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>When its updater last asked. Null for one that has none: a container, or a version from before there was one.</summary>
    public DateTimeOffset? UpdateAskedAt { get; set; }

    /// <summary>Why the last update failed, in the words of its updater.</summary>
    public string? UpdateProblem { get; set; }

    /// <summary>When its worker last asked for something to do. Null for one that has none: then software can't be changed.</summary>
    public DateTimeOffset? WorkAskedAt { get; set; }

    /// <summary>Whether its worker can shut down its machine and wake others. One from before 2026.12.7 can't.</summary>
    public bool KnowsPower { get; set; }

    /// <summary>Whether its worker can look again when somebody asks for that. One from before 2027.1.5 can't.</summary>
    public bool KnowsCheck { get; set; }

    /// <summary>Chosen by an Admin.</summary>
    public SilenceRule WhenSilent { get; set; }

    /// <summary>
    /// When Nexus first noticed that it is silent. Null while it reports. Not the same as the time of its last report: while Nexus
    /// itself is off, it hears nobody.
    /// </summary>
    public DateTimeOffset? SilenceSeenAt { get; set; }

    /// <summary>How long a silence has to be seen before it means something. By then it would have reported to a Nexus that was off.</summary>
    public static TimeSpan Patience(Source source) => TimeSpan.FromMinutes(source.IntervalMinutes + 5);

    /// <summary>To call when it reports, before that is noted. Gives the absence that ends now, if there was one.</summary>
    public AgentAbsence? Return(Source source, DateTimeOffset now)
    {
        var seen = SilenceSeenAt;
        SilenceSeenAt = null;
        return now - seen >= Patience(source) ? new() { SourceId = SourceId, From = LastContactAt, Until = now } : null;
    }

    /// <summary>It missed several reports in a row. That doesn't make its machine missing: it may only be switched off.</summary>
    public bool IsSilent(Source source, DateTimeOffset now) => now - LastContactAt > TimeSpan.FromMinutes(source.IntervalMinutes * 3 + 5);
}

/// <summary>A time that an agent was silent for, and came back after.</summary>
public sealed class AgentAbsence
{
    public Guid SourceId { get; init; }
    public DateTimeOffset From { get; init; }
    public DateTimeOffset Until { get; init; }
}

public enum Silence { None, Unexpected, Expected, TooLong }

/// <summary>That a machine goes off and comes back, as a workstation does every night.</summary>
/// <param name="Limit">How long it may be away before that is worth a message.</param>
public sealed record AbsencePattern(int Times, TimeSpan Longest, TimeSpan Limit)
{
    /// <summary>How long an absence counts. Long enough to remember the nights after a holiday.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(60);
    public const int MinDays = 3;

    /// <summary>The shortest limit covers a long weekend, of which a few nights say nothing yet.</summary>
    private static readonly TimeSpan MinLimit = TimeSpan.FromDays(4), MaxLimit = TimeSpan.FromDays(14);

    /// <summary>Null when it wasn't away on enough different days. Three times in one day is a problem, and not a habit.</summary>
    public static AbsencePattern? Of(IEnumerable<AgentAbsence> absences, DateTimeOffset now)
    {
        var recent = absences.Where(a => a.Until > now - Kept).ToList();
        if (recent.Select(a => a.Until.UtcDateTime.Date).Distinct().Count() < MinDays)
            return null;
        var longest = recent.Max(a => a.Until - a.From);
        var limit = longest * 1.5;
        return new(recent.Count, longest, limit < MinLimit ? MinLimit : limit > MaxLimit ? MaxLimit : limit);
    }
}

/// <summary>Whether an agent is heard, and whether its silence means anything.</summary>
/// <param name="Device">The machine it is on. Null when it isn't known.</param>
public sealed record AgentPresence(Agent Agent, Source Source, Device? Device, List<AgentAbsence> Absences)
{
    /// <summary>These are meant to stay on. One that keeps going off has a problem, and getting used to it would hide that.</summary>
    public bool IsMeantToStayOn => Device?.Kind is DeviceKind.Server or DeviceKind.Storage or DeviceKind.Router;

    /// <summary>What Nexus learned and goes by. Null when there is nothing, or when it doesn't matter.</summary>
    public AbsencePattern? Pattern(DateTimeOffset now) => Agent.WhenSilent == SilenceRule.Learned && !IsMeantToStayOn ? AbsencePattern.Of(Absences, now) : null;

    public Silence At(DateTimeOffset now) => !Agent.IsSilent(Source, now) ? Silence.None
        : Agent.WhenSilent == SilenceRule.Never ? Silence.Expected
        : Pattern(now) is not { } pattern ? Silence.Unexpected
        : now - Agent.LastContactAt > pattern.Limit ? Silence.TooLong : Silence.Expected;
}

/// <summary>Lets one agent enrol, once and for a short time.</summary>
public sealed class AgentInvitation
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    public string TokenHash { get; init; } = "";
    public DateTimeOffset ExpiresAt { get; init; } = DateTimeOffset.UtcNow + Lifetime;
}

/// <summary>Random words for programs. They are long enough that a plain hash is safe, unlike for passwords.</summary>
public static class AgentSecret
{
    public static string Create() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
}
