using System.Security.Cryptography;
using System.Text.Json;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>Reads and changes software through what the machine has for that. Only the worker changes anything.</summary>
internal interface ISoftwareManager
{
    /// <summary>Changes nothing, and needs no rights.</summary>
    /// <exception cref="AgentException" />
    SoftwareReport Read(List<string> notes);

    /// <summary>Has the machine look for updates. That changes what it knows, not what is installed.</summary>
    void Refresh();

    /// <summary>Everything that would happen, also to software that nobody named.</summary>
    /// <exception cref="AgentException">It can't be done.</exception>
    List<PlannedChange> Plan(WorkOrder order);

    /// <summary>What is missing in what <see cref="Plan"/> said, and why, for people.</summary>
    string? LeftOut(WorkOrder order) => null;

    /// <summary>Does what <see cref="Plan"/> said just before.</summary>
    /// <returns>What went wrong, for people. What was done is read back by the caller.</returns>
    string? Apply(WorkOrder order, List<PlannedChange> changes);

    /// <summary>Whether this is how it is now.</summary>
    bool IsDone(PlannedChange change);

    /// <summary>What is there now, when <see cref="Plan"/> couldn't say the version.</summary>
    PlannedChange Outcome(PlannedChange change) => change;
    bool RestartNeeded();
    void Restart();
    void ShutDown();
}

internal static class SoftwareReader
{
    /// <summary>Null where there is nothing that Nexus knows how to use, and in a container for one application.</summary>
    public static ISoftwareManager? Manager => ManagerFor(null);

    /// <param name="say">Gets what the package manager says while it is at work.</param>
    public static ISoftwareManager? ManagerFor(Action<string>? say) => Environment.GetEnvironmentVariable("NEXUS_AGENT_DATA") is not null ? null
        : OperatingSystem.IsWindows() ? new WindowsSoftware(Tool.Run, say) : File.Exists("/usr/bin/apt-get") && File.Exists("/usr/bin/dpkg-query") ? new Apt(Tool.Run, loud: say is null ? null : Tool.Telling(say)) : null;

    /// <summary>A problem here is only a note: Nexus keeps the list that it had, and no device counts as missing.</summary>
    public static AgentReport Add(AgentReport report, string? known)
    {
        if (report.Host is null || Manager is not { } manager)
            return report;
        try
        {
            var software = manager.Read(report.Notes);
            var hash = Hash(software);
            return report with { Software = hash == known ? null : software, SoftwareHash = hash };
        }
        catch (Exception e) // whatever it is: an agent that doesn't report at all can't say what is wrong
        {
            report.Notes.Add($"The installed software could not be read: {e.Message}");
            return report;
        }
    }

    public static string Hash(SoftwareReport software) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(software, ProtocolJson.Default.SoftwareReport)));
}
