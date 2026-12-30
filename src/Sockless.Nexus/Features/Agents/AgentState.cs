using System.Reflection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Agents;

/// <summary>What this Nexus is. Agents are released together with it, follow it, and never run ahead of it.</summary>
public sealed record NexusVersion(string Text)
{
    public static NexusVersion OfThisBuild { get; } = new(typeof(NexusVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0]);
}

public sealed record AgentState(AgentPresence Presence, CollectionRun? Last, NexusVersion Nexus)
{
    public Agent Agent => Presence.Agent;
    public Source Source => Presence.Source;

    /// <summary>What is worth knowing about its version. Null when there is nothing to say.</summary>
    public string? VersionNote => Agent switch
    {
        _ when !IsOld => null,
        _ when !AgentRelease.IsNewer(Nexus.Text, Agent.Version) => "Not the version of Nexus",
        { UpdateAskedAt: null } => "Update by hand",
        { AutoUpdate: false } => "Updates are off",
        { UpdateProblem: not null } => "Update failed",
        _ => "Updates within two hours",
    };

    public bool IsOld => Agent.Version != Nexus.Text;

    public (string Tone, string Text) Badge => (Last?.Outcome, Presence.At(DateTimeOffset.UtcNow)) switch
    {
        (_, Silence.Expected) => ("", "Away"),
        (_, Silence.Unexpected or Silence.TooLong) => ("danger", "Silent"),
        (null, _) => ("info", "Waiting"),
        (RunOutcome.Partial, _) => ("warning", "Incomplete"),
        _ => ("success", "Reporting"),
    };

    /// <summary>What happens when it stops reporting, and why.</summary>
    public string WhenSilent => (Agent.WhenSilent, Presence.Pattern(DateTimeOffset.UtcNow)) switch
    {
        (SilenceRule.Never, _) => "No alert, however long it takes",
        (SilenceRule.Always, _) => "An alert, every time",
        (_, { } pattern) => $"It comes and goes: away {pattern.Times} times in the last {AbsencePattern.Kept.Days} days, for up to {Long(pattern.Longest)}. An alert only comes after {Long(pattern.Limit)}",
        _ when Presence.IsMeantToStayOn => $"An alert. Nexus doesn't get used to it for a {Presence.Device!.Kind.Label().ToLowerInvariant()}",
        _ => $"An alert, until it was away and came back on {AbsencePattern.MinDays} different days",
    };

    private static string Long(TimeSpan time) => time.TotalHours < 48 ? $"{Math.Ceiling(time.TotalHours):0} hours" : $"{Math.Ceiling(time.TotalDays):0} days";
}
