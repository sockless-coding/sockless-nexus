using System.Security.Cryptography;
using System.Text;

namespace Sockless.Nexus.Domain;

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

    /// <summary>It missed several reports in a row. That doesn't make its machine missing: it may only be switched off.</summary>
    public bool IsSilent(Source source, DateTimeOffset now) => now - LastContactAt > TimeSpan.FromMinutes(source.IntervalMinutes * 3 + 5);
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
