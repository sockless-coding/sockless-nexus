using System.Reflection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Agents;

/// <summary>What this Nexus is. Agents are released together with it, follow it, and never run ahead of it.</summary>
public sealed record NexusVersion(string Text)
{
    public static NexusVersion OfThisBuild { get; } = new(typeof(NexusVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0]);
}

public sealed record AgentState(Agent Agent, Source Source, CollectionRun? Last, NexusVersion Nexus)
{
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

    public (string Tone, string Text) Badge => (Last?.Outcome, Agent.IsSilent(Source, DateTimeOffset.UtcNow)) switch
    {
        (_, true) => ("danger", "Silent"),
        (null, _) => ("info", "Waiting"),
        (RunOutcome.Partial, _) => ("warning", "Incomplete"),
        _ => ("success", "Reporting"),
    };
}
