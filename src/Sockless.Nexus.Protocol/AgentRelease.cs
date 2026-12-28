namespace Sockless.Nexus.Protocol;

/// <summary>The files of a release that an update of an agent needs, and which version is newer. Nexus and the agent both check this.</summary>
public static class AgentRelease
{
    /// <summary>The version and the SHA-256 of each program, and the signature of that file.</summary>
    public const string Sums = "sockless-nexus-agent.sha256", Signature = Sums + ".sig";
    public const int MaxProgramBytes = 100 * 1024 * 1024;

    private static readonly string[] Programs = ["sockless-nexus-agent-linux-x64", "sockless-nexus-agent-linux-arm64", "sockless-nexus-agent-win-x64.exe"];

    /// <summary>Null when there is no program for this system.</summary>
    public static string? ProgramFor(string system) => Programs.FirstOrDefault(p => p == $"sockless-nexus-agent-{system}" || p == $"sockless-nexus-agent-{system}.exe");

    public static bool IsFile(string name) => name is Sums or Signature || Programs.Contains(name);

    /// <summary>Only for a version that <see cref="IsReleased"/> and a file that <see cref="IsFile"/>.</summary>
    public static Uri Address(string version, string file) => new($"https://github.com/sockless-coding/sockless-nexus/releases/download/{version}/{file}");

    /// <summary>Such as 2026.12.1. A development version is not.</summary>
    public static bool IsReleased(string version) => Parse(version) is not null;

    /// <summary>False when either isn't a released version: then nobody can say which one is newer.</summary>
    public static bool IsNewer(string version, string than) => Parse(version) is { } a && Parse(than) is { } b && a > b;

    private static Version? Parse(string text) => Version.TryParse(text, out var version) && version is { Major: > 0, Build: >= 0, Revision: < 0 } && version.ToString() == text ? version : null;
}
