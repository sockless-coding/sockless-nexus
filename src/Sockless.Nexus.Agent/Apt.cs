using System.Text.RegularExpressions;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>
/// Debian, Ubuntu and what is made of them, such as Proxmox. Software only comes from the sources that the machine has already, and
/// apt checks their signatures.
/// </summary>
/// <param name="root">Another folder in tests.</param>
/// <param name="loud">Runs what somebody may want to watch.</param>
internal sealed partial class Apt(Tool.Runner run, string root = "/", Tool.Runner? loud = null) : ISoftwareManager
{
    /// <summary>Keep settings that a person changed, wait for another apt, and never remove essential packages.</summary>
    private static readonly string[] Unattended = ["-y", "-q", "-o", "Dpkg::Options::=--force-confdef", "-o", "Dpkg::Options::=--force-confold", "-o", "DPkg::Lock::Timeout=300"];

    public SoftwareReport Read(List<string> notes)
    {
        var installed = Installed();
        var updates = Simulate(["dist-upgrade"], out var problem).Where(c => c.From is not null && c.To is not null).ToDictionary(c => c.Id);
        if (problem is not null)
            notes.Add($"Updates could not be looked up: {problem}");
        var system = File.ReadLines(At("etc/os-release")).Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToLookup(p => p[0], p => p[1].Trim('"'));
        return new()
        {
            System = system["ID"].FirstOrDefault() ?? "", Release = system["VERSION_CODENAME"].FirstOrDefault() ?? "",
            CheckedAt = CheckedAt(), RestartNeeded = RestartNeeded(installed.Select(p => p.Id)),
            Items = [.. installed.Select(p => updates.GetValueOrDefault(p.Id) is { } update ? p with { Available = update.To, IsSecurity = update.IsSecurity } : p)],
        };
    }

    private List<SoftwareItemReport> Installed()
    {
        var list = run("dpkg-query", "-W", "-f", @"${binary:Package}|${Version}|${source:Package}|${source:Version}|${db:Status-Status}\n");
        if (list.Code != 0)
            throw new AgentException(list.Reason());
        return [.. from line in list.Output.Split('\n') let p = line.Split('|') where p.Length == 5 && p[4].Trim() == "installed"
                   let id = p[0].EndsWith(":" + Architecture, StringComparison.Ordinal) ? p[0][..p[0].LastIndexOf(':')] : p[0]
                   select new SoftwareItemReport(id, id, SoftwareForm.Package) { Version = p[1], Source = SourceOf(p[2]), SourceVersion = SourceOf(p[2]) == p[2] ? p[3] : p[1], IsManaged = true }];
    }

    private string Architecture => field ??= run("dpkg", "--print-architecture").Output.Trim();

    /// <summary>A signed kernel is made from the one that vulnerabilities are listed for.</summary>
    internal static string SourceOf(string source) => SignedKernel().Match(source) is { Success: true } match ? "linux" + match.Groups[1].Value : source;

    private DateTimeOffset? CheckedAt()
    {
        try
        {
            // Changes with every look, also when there was nothing new.
            var stamp = new FileInfo(At("var/lib/apt/periodic/update-success-stamp"));
            var folder = new DirectoryInfo(At("var/lib/apt/lists/partial"));
            var last = new[] { stamp.Exists ? stamp.LastWriteTimeUtc : default, folder.Exists ? folder.LastWriteTimeUtc : default }.Max();
            return last == default ? null : new DateTimeOffset(last.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Refresh()
    {
        var update = (loud ?? run)("apt-get", "update", "-q", "-o", "DPkg::Lock::Timeout=300");
        if (update.Code != 0)
            throw new AgentException($"The package lists could not be brought up to date: {update.Reason()}");
    }

    public List<PlannedChange> Plan(WorkOrder order)
    {
        var changes = Simulate(Arguments(order), out var problem);
        return problem is null ? changes : throw new AgentException(problem);
    }

    public string? Apply(WorkOrder order, List<PlannedChange> changes)
    {
        var result = (loud ?? run)("apt-get", [.. Unattended, .. changes.Exists(c => c.To is null) ? (string[])[] : ["--no-remove"], .. Arguments(order)]);
        return result.Code == 0 ? null : result.Reason();
    }

    public bool IsDone(PlannedChange change)
    {
        var result = run("dpkg-query", "-W", "-f", "${Version}|${db:Status-Status}", Checked(change.Id));
        var version = result.Code == 0 && result.Output.Split('|') is [var text, "installed"] ? text : null;
        return version == change.To;
    }

    /// <summary>What to ask of apt-get. Every name is one that it knows exactly: otherwise it takes a name for a pattern.</summary>
    private string[] Arguments(WorkOrder order)
    {
        switch (order.Action)
        {
            case WorkAction.UpdateAll when !order.SecurityOnly:
                return ["dist-upgrade"];
            case WorkAction.UpdateAll:
                var security = Simulate(["dist-upgrade"], out var problem).Where(c => c is { IsSecurity: true, From: not null, To: not null }).Select(c => $"{Checked(c.Id)}={Version(c.To!)}").ToList();
                return problem is not null ? throw new AgentException(problem) : ["install", "--only-upgrade", .. security];
            case WorkAction.Install or WorkAction.Update:
                return ["install", .. order.Action == WorkAction.Update ? (string[])["--only-upgrade"] : [], .. order.Targets.Select(t => $"{Checked(t.Id)}={Version(Candidate(t.Id))}")];
            case WorkAction.Remove:
                var installed = Installed().Select(p => p.Id).ToHashSet();
                return order.Targets.Find(t => !installed.Contains(t.Id)) is { } missing ? throw new AgentException($"{missing.Id} is not installed.") : ["remove", .. order.Targets.Select(t => Checked(t.Id))];
            default:
                throw new AgentException("This agent doesn't know how to do that.");
        }
    }

    private string Candidate(string name)
    {
        var lines = run("apt-cache", "policy", Checked(name)).Output.Split('\n');
        var at = Array.IndexOf(lines, name + ":"); // it also answers with names that only look like it
        return at >= 0 && at + 2 < lines.Length && lines[at + 2].Trim() is ['C', 'a', 'n', 'd', 'i', 'd', 'a', 't', 'e', ':', ' ', .. var version] && version != "(none)"
            ? version : throw new AgentException($"No source of this machine has {name}.");
    }

    private static string Checked(string name) => Name().IsMatch(name) ? name : throw new AgentException($"\"{name}\" is not the name of a package.");

    /// <summary>A plus or minus at the end would mean something else to apt.</summary>
    private static string Version(string version) => VersionText().IsMatch(version) ? version : throw new AgentException($"\"{version}\" is not a version that can be asked for.");

    private List<PlannedChange> Simulate(string[] arguments, out string? problem)
    {
        problem = null;
        if (arguments is ["install", "--only-upgrade"])
            return [];
        var result = run("apt-get", ["-s", "-q", .. arguments]);
        if (result.Code != 0)
            problem = result.Reason();
        return ParseSimulation(result.Output);
    }

    public static List<PlannedChange> ParseSimulation(string output) => [.. output.Split('\n').Select(l => Step().Match(l)).Where(m => m.Success).Select(m =>
    {
        string? Text(string group) => m.Groups[group] is { Success: true, Value: var value } ? value : null;
        return m.Groups["what"].Value == "Remv" ? new PlannedChange(Text("name")!, Text("name")!, SoftwareForm.Package, Text("old"), null)
            : new(Text("name")!, Text("name")!, SoftwareForm.Package, Text("old"), Text("new")) { IsSecurity = Text("from")?.Contains("-security", StringComparison.OrdinalIgnoreCase) == true };
    }).OrderBy(c => c.Id, StringComparer.Ordinal)];

    public bool RestartNeeded() => RestartNeeded(Installed().Select(p => p.Id));

    /// <summary>Not every system writes that file, so a newer kernel of the same kind than the one that runs counts too.</summary>
    private bool RestartNeeded(IEnumerable<string> packages)
    {
        if (File.Exists(At("run/reboot-required")))
            return true;
        if (!File.Exists(At("proc/sys/kernel/osrelease")) || File.Exists(At("run/systemd/container")))
            return false;
        var running = File.ReadAllText(At("proc/sys/kernel/osrelease")).Trim();
        var kind = running[(running.LastIndexOf('-') + 1)..];
        var kernels = packages.Select(p => Kernel().Match(p)).Where(m => m.Success).Select(m => m.Groups[1].Value).Where(k => k.EndsWith("-" + kind, StringComparison.Ordinal)).ToList();
        return kernels.Contains(running) && kernels.Exists(k => DebianVersion.Order.Compare(k, running) > 0);
    }

    public void Restart() => run("systemctl", "reboot");
    public void ShutDown() => run("systemctl", "poweroff");

    private string At(string path) => Path.Combine(root, path);

    [GeneratedRegex("^linux-signed(?:-(?:amd64|arm64|i386|armhf))?(-.+)?$")]
    private static partial Regex SignedKernel();

    [GeneratedRegex("^(?:linux-image|proxmox-kernel|pve-kernel)-([0-9].*?)(?:-signed)?$")]
    private static partial Regex Kernel();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9+.\-]*(:[a-z0-9]+)?\z")]
    private static partial Regex Name();

    [GeneratedRegex(@"^[0-9][A-Za-z0-9.+:~\-]*(?<![+\-])\z")]
    private static partial Regex VersionText();

    /// <summary>Such as "Inst openssl [3.0.1-1] (3.0.2-1 Debian-Security:12/oldstable-security [amd64])".</summary>
    [GeneratedRegex(@"^(?<what>Inst|Remv) (?<name>\S+)(?: \[(?<old>[^\]]+)\])?(?: \((?<new>\S+) (?<from>[^)]*)\))?")]
    private static partial Regex Step();
}
