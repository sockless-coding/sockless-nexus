using System.Reflection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Agents;

public sealed record AgentState(Agent Agent, Source Source, CollectionRun? Last)
{
    /// <summary>Agents are released together with Nexus, and have the same version.</summary>
    public static string Version { get; } = typeof(AgentState).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public bool IsOld => Agent.Version != Version;

    public (string Tone, string Text) Badge => (Last?.Outcome, Agent.IsSilent(Source, DateTimeOffset.UtcNow)) switch
    {
        (_, true) => ("danger", "Silent"),
        (null, _) => ("info", "Waiting"),
        (RunOutcome.Partial, _) => ("warning", "Incomplete"),
        _ => ("success", "Reporting"),
    };
}
