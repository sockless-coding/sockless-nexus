using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>What the worker found, kept for the agent: only an administrator can ask for all of it.</summary>
internal sealed record FoundOnWindows(DateTimeOffset At, List<WindowsUpdate> Updates, List<WingetPackage> Packages, string? Problem);

/// <summary>As the script below writes it.</summary>
internal sealed record WindowsUpdate(string Id, string Title, string Kb, bool Security);
internal sealed record UpdateAnswer(List<WindowsUpdate> Updates, List<string> Failed);
internal sealed record WingetPackage(string Id, string Name, string Version, string? Available);

/// <summary>
/// Windows Update for the system, and winget for applications. As SYSTEM, winget only knows what is installed for everyone on the
/// machine. That is all that is managed here.
/// </summary>
internal sealed partial class WindowsSoftware(Tool.Runner run) : ISoftwareManager
{
    private const string CurrentVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", Uninstall = @"Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(6);
    private static string FoundPath => Path.Combine(AgentConfig.Folder, "updates.json");

    /// <summary>
    /// Always this same text. What to install arrives as JSON on its standard input, and is only compared with the ids that Windows
    /// Update gives itself. Leaves out drivers, previews, and definitions of Defender, which update themselves.
    /// </summary>
    private const string Script = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
        $install = @(([Console]::In.ReadToEnd() | ConvertFrom-Json).Install)
        $session = New-Object -ComObject Microsoft.Update.Session
        $session.ClientApplicationID = 'Sockless Nexus agent'
        $found = $session.CreateUpdateSearcher().Search("IsInstalled=0 and IsHidden=0 and Type='Software'")
        $updates = @(); $failed = @()
        $chosen = New-Object -ComObject Microsoft.Update.UpdateColl
        foreach ($update in $found.Updates) {
            $categories = @($update.Categories | ForEach-Object { $_.CategoryID })
            if ($update.BrowseOnly -or $update.InstallationBehavior.CanRequestUserInput -or $categories -contains 'e0789628-ce08-4437-be74-2495b842f43b') { continue }
            $id = $update.Identity.UpdateID
            $updates += [pscustomobject]@{ Id = $id; Title = $update.Title; Kb = (@($update.KBArticleIDs | ForEach-Object { "KB$_" }) -join ' ')
                Security = [bool]($update.MsrcSeverity -or $categories -contains '0fa1201d-4330-4fa8-8ae9-b877473b6441' -or $categories -contains 'e6cf1350-c01b-414d-a61f-263d14d133b4') }
            if ($install -contains $id) { if (-not $update.EulaAccepted) { $update.AcceptEula() }; [void]$chosen.Add($update) }
        }
        if ($chosen.Count -gt 0) {
            $downloader = $session.CreateUpdateDownloader(); $downloader.Updates = $chosen; [void]$downloader.Download()
            $installer = $session.CreateUpdateInstaller(); $installer.Updates = $chosen; $installer.AllowSourcePrompts = $false
            $result = $installer.Install()
            for ($i = 0; $i -lt $chosen.Count; $i++) {
                $one = $result.GetUpdateResult($i)
                if ($one.ResultCode -ne 2) { $failed += "$($chosen.Item($i).Title): 0x$($one.HResult.ToString('X8'))" }
            }
        }
        [pscustomobject]@{ Updates = $updates; Failed = $failed } | ConvertTo-Json -Depth 4 -Compress
        """;

    /// <summary>Installed in this run. Windows only finishes some of them with a restart, and until then still offers a few.</summary>
    private readonly HashSet<string> _installed = [];

    private static UpdateAnswer WindowsUpdates(IEnumerable<string> install)
    {
        var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var ids = $$"""{"Install":[{{string.Join(",", install.Select(i => $"\"{Guid.Parse(i)}\""))}}]}""";
        var result = Tool.RunWith(ids, powershell, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)));
        return result.Code == 0 && result.Output.IndexOf('{') is var start and >= 0 ? JsonSerializer.Deserialize(result.Output[start..], AgentJson.Default.UpdateAnswer)! : throw new AgentException($"Windows Update could not be asked: {result.Reason()}");
    }

    private static string? Winget
    {
        get
        {
            // For SYSTEM it is on no path.
            var apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            try
            {
                return Directory.GetDirectories(apps, "Microsoft.DesktopAppInstaller_*__8wekyb3d8bbwe").Select(d => Path.Combine(d, "winget.exe")).Where(File.Exists)
                    .OrderByDescending(p => Version.TryParse(p.Split('_')[1], out var v) ? v : new()).FirstOrDefault();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private List<WingetPackage> Packages()
    {
        if (Winget is not { } winget)
            throw new AgentException("winget is not there, so applications can't be updated.");
        var result = run(winget, "list", "--source", "winget", "--accept-source-agreements", "--disable-interactivity");
        return ParseWinget(result.Output) is { Count: > 0 } packages || result.Code == 0 ? ParseWinget(result.Output) : throw new AgentException($"winget could not be asked: {result.Reason()}");
    }

    /// <summary>
    /// It only writes tables, in the language of the machine. So this looks at the form of a line, from its end: an id has a dot in it
    /// and a letter before, and a version starts with a number, or is not known.
    /// </summary>
    internal static List<WingetPackage> ParseWinget(string output) => [.. output.Split('\n').Select(l => WingetLine().Match(l[(l.TrimEnd('\r').LastIndexOf('\r') + 1)..].TrimEnd())).Where(m => m.Success)
        .Select(m => new WingetPackage(m.Groups["id"].Value, m.Groups["name"].Value.Trim(), m.Groups["version"].Value, m.Groups["available"] is { Success: true, Value: var available } ? available : null)).DistinctBy(p => p.Id)];

    public void RefreshWhenOld()
    {
        if (Found() is not { } found || DateTimeOffset.UtcNow - found.At > MaxAge)
            Refresh();
    }

    public void Refresh()
    {
        List<string> problems = [];
        T Try<T>(Func<T> read, T nothing)
        {
            try
            {
                return read();
            }
            catch (Exception e) when (e is AgentException or JsonException)
            {
                problems.Add(e.Message);
                return nothing;
            }
        }
        var found = new FoundOnWindows(DateTimeOffset.UtcNow, Try(() => WindowsUpdates([]).Updates, []), Try(Packages, []), null);
        File.WriteAllText(FoundPath, JsonSerializer.Serialize(found with { Problem = problems.Count == 0 ? null : string.Join(" ", problems) }, AgentJson.Default.FoundOnWindows));
    }

    private static FoundOnWindows? Found()
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(FoundPath), AgentJson.Default.FoundOnWindows);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static (string Name, string Version)[] Programs()
    {
        List<(string, string)> programs = [];
        foreach (var part in (string[])[@"SOFTWARE\", @"SOFTWARE\WOW6432Node\"])
        {
            using var list = Registry.LocalMachine.OpenSubKey(part + Uninstall);
            foreach (var key in list?.GetSubKeyNames() ?? [])
            {
                using var program = list!.OpenSubKey(key);
                // What Windows itself hides in its list: parts of programs, and updates of them.
                if (program?.GetValue("DisplayName") is string name && name.Trim() != "" && program.GetValue("SystemComponent") is not 1 && program.GetValue("ParentKeyName") is null)
                    programs.Add((name.Trim(), program.GetValue("DisplayVersion") as string ?? ""));
            }
        }
        return [.. programs.Distinct()];
    }

    public SoftwareReport Read(List<string> notes)
    {
        if (!OperatingSystem.IsWindows())
            throw new AgentException("This is not Windows.");
        var found = Found();
        if (found is null)
            notes.Add("Updates were not looked up yet. That happens within a few minutes after installing.");
        else if (found.Problem is { } problem)
            notes.Add(problem);
        using var system = Registry.LocalMachine.OpenSubKey(CurrentVersion);
        var packages = (found?.Packages ?? []).ToLookup(p => p.Name);
        var programs = Programs();
        var known = programs.Select(p => p.Name).ToHashSet();
        return new()
        {
            System = "windows", Release = $"{Environment.OSVersion.Version.Build}.{system?.GetValue("UBR") ?? 0}", IsServer = system?.GetValue("InstallationType") is string type && type.StartsWith("Server", StringComparison.Ordinal),
            CheckedAt = found?.At, RestartNeeded = RestartNeeded(),
            Items =
            [
                .. from p in programs let managed = packages[p.Name].FirstOrDefault()
                   select new SoftwareItemReport(managed?.Id ?? p.Name, p.Name, SoftwareForm.Application) { Version = managed?.Version ?? p.Version, Available = managed?.Available, IsManaged = managed is not null },
                .. from p in packages.SelectMany(p => p) where !known.Contains(p.Name) select new SoftwareItemReport(p.Id, p.Name, SoftwareForm.Application) { Version = p.Version, Available = p.Available, IsManaged = true },
                .. from u in found?.Updates ?? [] select new SoftwareItemReport(u.Id, u.Title, SoftwareForm.SystemUpdate) { Available = u.Kb, IsSecurity = u.Security, IsManaged = true },
            ],
        };
    }

    public List<PlannedChange> Plan(WorkOrder order)
    {
        // The last look, which is from just before a preview. Asking again takes minutes.
        var found = Found() ?? throw new AgentException("Updates were not looked up yet.");
        if (order.Action == WorkAction.UpdateAll && found.Problem is { } problem)
            throw new AgentException(problem);
        PlannedChange Update(WindowsUpdate u) => new(u.Id, u.Title, SoftwareForm.SystemUpdate, null, u.Kb) { IsSecurity = u.Security };
        PlannedChange To(WingetPackage p, string? version) => new(p.Id, p.Name, SoftwareForm.Application, p.Version, version);
        WingetPackage Installed(WorkTarget t) => found.Packages.Find(p => p.Id == t.Id) ?? throw new AgentException($"winget doesn't know {t.Id} as installed for everyone on this machine.");
        return [.. (order.Action switch
        {
            WorkAction.UpdateAll => [.. found.Updates.Where(u => u.Security || !order.SecurityOnly).Select(Update), .. found.Packages.Where(p => p.Available is not null && !order.SecurityOnly).Select(p => To(p, p.Available))],
            WorkAction.Update => order.Targets.Select(t => t.Form == SoftwareForm.SystemUpdate ? Update(found.Updates.Find(u => u.Id == t.Id) ?? throw new AgentException("Windows Update doesn't offer this any more."))
                : Installed(t) is { Available: { } version } package ? To(package, version) : throw new AgentException($"There is no update for {t.Id}.")),
            WorkAction.Remove => order.Targets.Select(t => t.Form == SoftwareForm.SystemUpdate ? throw new AgentException("Updates of Windows can't be removed from here.") : To(Installed(t), null)),
            WorkAction.Install => order.Targets.Select(Look),
            _ => throw new AgentException("This agent doesn't know how to do that."),
        }).OrderBy(c => c.Id, StringComparer.Ordinal)];
    }

    private PlannedChange Look(WorkTarget target)
    {
        if (Winget is not { } winget)
            throw new AgentException("winget is not there, so applications can't be installed.");
        if (Found()!.Packages.Exists(p => p.Id == target.Id))
            throw new AgentException($"{target.Id} is installed already.");
        var result = run(winget, "show", "--id", Checked(target.Id), "--exact", "--source", "winget", "--accept-source-agreements", "--disable-interactivity");
        return result.Code == 0 && ParseShow(result.Output, target.Id) is var (name, version) ? new(target.Id, name, SoftwareForm.Application, null, version) : throw new AgentException($"winget has no {target.Id}. Use its id, such as Git.Git.");
    }

    /// <summary>"Found Git [Git.Git]", and below it the version, in the language of the machine.</summary>
    internal static (string Name, string Version)? ParseShow(string output, string id)
    {
        var lines = output.Split('\n').Select(l => l[(l.TrimEnd('\r').LastIndexOf('\r') + 1)..].Trim()).ToList();
        var at = lines.FindIndex(l => l.EndsWith($"[{id}]", StringComparison.Ordinal));
        if (at < 0 || at + 1 >= lines.Count || lines[at + 1].Split(':', 2) is not [_, var version] || !WingetVersion().IsMatch(version.Trim()))
            return null;
        var title = lines[at][..^(id.Length + 2)].Trim();
        return (title[(title.IndexOf(' ') + 1)..], version.Trim());
    }

    public string? Apply(WorkOrder order, List<PlannedChange> changes)
    {
        List<string> problems = [];
        foreach (var change in changes.Where(c => c.Form == SoftwareForm.Application))
        {
            string[] what = (change.From, change.To) switch
            {
                (_, null) => ["uninstall"],
                (null, var to) => ["install", "--scope", "machine", "--version", CheckedVersion(to), "--accept-package-agreements"],
                (_, var to) => ["upgrade", "--version", CheckedVersion(to), "--accept-package-agreements"],
            };
            var result = run(Winget ?? throw new AgentException("winget is not there."), [.. what, "--id", Checked(change.Id), "--exact", "--source", "winget", "--silent", "--accept-source-agreements", "--disable-interactivity"]);
            if (result.Code != 0)
                problems.Add($"{change.Name}: winget ended with 0x{result.Code:X8}.");
        }
        if (changes.Where(c => c.Form == SoftwareForm.SystemUpdate).Select(c => c.Id).ToList() is { Count: > 0 } updates)
        {
            var answer = WindowsUpdates(updates);
            problems.AddRange(answer.Failed);
            _installed.UnionWith(updates.Where(u => !changes.Exists(c => c.Id == u && answer.Failed.Exists(f => f.StartsWith(c.Name, StringComparison.Ordinal)))));
        }
        Refresh();
        return problems.Count == 0 ? null : string.Join(" ", problems);
    }

    public bool IsDone(PlannedChange change)
    {
        if (change.Form == SoftwareForm.SystemUpdate)
            return _installed.Contains(change.Id);
        if (Found() is not { } found)
            return false;
        return found.Packages.Find(p => p.Id == change.Id)?.Version == change.To;
    }

    public bool RestartNeeded()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        using var update = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
        using var servicing = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
        return update is not null || servicing is not null;
    }

    public void Restart() => run(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/r", "/t", "60", "/c", "Restart asked for in Sockless Nexus");

    private static string Checked(string id) => WingetId().IsMatch(id) ? id : throw new AgentException($"\"{id}\" is not an id of winget.");
    private static string CheckedVersion(string version) => WingetVersion().IsMatch(version) ? version : throw new AgentException($"\"{version}\" is not a version.");

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+\-]{0,127}\z")]
    private static partial Regex WingetId();

    [GeneratedRegex(@"^[vV]?[0-9][A-Za-z0-9._+\-]{0,63}(?: \([0-9]+\))?\z")]
    private static partial Regex WingetVersion();

    [GeneratedRegex(@"^(?<name>\S.*?)\s+(?<id>[A-Za-z0-9][A-Za-z0-9_+\-]*[A-Za-z][A-Za-z0-9_+\-]*(?:\.[A-Za-z0-9_+\-]+)+|[0-9A-Za-z][A-Za-z0-9_+\-]*(?:\.[A-Za-z0-9_+\-]*[A-Za-z][A-Za-z0-9_+\-]*)+)\s+(?<version>(?:[<>] )?[vV]?[0-9]\S*(?: \([0-9]+\))?|Unknown)(?:\s+(?<available>[vV]?[0-9]\S*(?: \([0-9]+\))?))?$")]
    private static partial Regex WingetLine();
}
