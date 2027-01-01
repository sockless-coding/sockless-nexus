using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>What the worker found, kept for the agent: only an administrator can ask for all of it.</summary>
/// <param name="Problem">With Windows Update.</param>
/// <param name="PackagesProblem">With winget. The updates of Windows don't need it.</param>
/// <param name="Users">Also of users who are signed out now, from when they were last signed in.</param>
/// <param name="StoreApps">Null when an older agent wrote this, or when they were never read.</param>
internal sealed record FoundOnWindows(DateTimeOffset At, List<WindowsUpdate> Updates, List<WingetPackage> Packages, string? Problem, string? PackagesProblem = null,
    List<StoreApp>? StoreApps = null, string? StoreProblem = null, List<UserPrograms>? Users = null);

/// <summary>As the script below writes it.</summary>
internal sealed record WindowsUpdate(string Id, string Title, string Kb, bool Security);
internal sealed record UpdateAnswer(List<WindowsUpdate> Updates, List<string> Failed);

/// <param name="Key">What Windows calls it in the list of this user.</param>
internal sealed record UserProgram(string Key, string Name, string Version);
internal sealed record UserPrograms(string Sid, string Account, List<UserProgram> Programs);

/// <param name="Id">The family name of its package, which stays the same with every version.</param>
internal sealed record StoreApp(string Id, string Name, string Version);

/// <summary>As the script below writes it.</summary>
/// <param name="Package">Its name without the publisher.</param>
internal sealed record StorePackage(string Id, string Package, string Version, string? Folder);
internal sealed record StoreAnswer(List<StorePackage> Apps);
internal sealed record WingetPackage(string Id, string Name, string Version, string? Available);

/// <summary>
/// Windows Update for the system, and winget for applications. As SYSTEM, winget only knows what is installed for everyone on the
/// machine. That is all that is managed here.
/// </summary>
/// <param name="say">Gets what is going on, while it is.</param>
internal sealed partial class WindowsSoftware(Tool.Runner run, Action<string>? say = null) : ISoftwareManager
{
    private const string CurrentVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", Uninstall = @"Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(6);
    private static string FoundPath => Path.Combine(AgentConfig.Folder, "updates.json");

    /// <summary>
    /// Always this same text. What to install arrives as JSON on its standard input, and is only compared with the ids that Windows
    /// Update gives itself. What it writes as an error is for whoever watches. Leaves out drivers, previews, and definitions of Defender, which update themselves.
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
            [Console]::Error.WriteLine("Downloading $($chosen.Count) from Windows Update")
            $downloader = $session.CreateUpdateDownloader(); $downloader.Updates = $chosen; [void]$downloader.Download()
            foreach ($update in $chosen) { [Console]::Error.WriteLine("Installing $($update.Title)") }
            $installer = $session.CreateUpdateInstaller(); $installer.Updates = $chosen; $installer.AllowSourcePrompts = $false
            $result = $installer.Install()
            for ($i = 0; $i -lt $chosen.Count; $i++) {
                $one = $result.GetUpdateResult($i)
                [Console]::Error.WriteLine("$(if ($one.ResultCode -eq 2) { 'Installed' } else { 'Failed' }): $($chosen.Item($i).Title)")
                if ($one.ResultCode -ne 2) { $failed += "$($chosen.Item($i).Title): 0x$($one.HResult.ToString('X8'))" }
            }
        }
        [pscustomobject]@{ Updates = $updates; Failed = $failed } | ConvertTo-Json -Depth 4 -Compress
        """;

    /// <summary>
    /// Only asks Windows what is installed, for any user, and never the Store: looking for updates there may already start them.
    /// A version that waits for its users is left out. Without the cmdlet there are no such apps.
    /// </summary>
    private const string StoreScript = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
        $apps = @()
        if (Get-Command Get-AppxPackage -ErrorAction Ignore) {
            $apps = @(Get-AppxPackage -AllUsers | Where-Object {
                $states = @($_.PackageUserInformation | ForEach-Object { "$($_.InstallState)" })
                "$($_.SignatureKind)" -eq 'Store' -and -not $_.IsFramework -and -not $_.IsResourcePackage -and ($states.Count -eq 0 -or @($states | Where-Object { $_ -ne 'Staged' }).Count -gt 0)
            } | ForEach-Object { [pscustomobject]@{ Id = $_.PackageFamilyName; Package = $_.Name; Version = "$($_.Version)"; Folder = $_.InstallLocation } })
        }
        [pscustomobject]@{ Apps = $apps } | ConvertTo-Json -Depth 4 -Compress
        """;

    /// <summary>Installed in this run. Windows only finishes some of them with a restart, and until then still offers a few.</summary>
    private readonly HashSet<string> _installed = [];

    private UpdateAnswer WindowsUpdates(IEnumerable<string> install)
    {
        var ids = $$"""{"Install":[{{string.Join(",", install.Select(i => $"\"{Guid.Parse(i)}\""))}}]}""";
        var result = PowerShell(Script, new(ids, Error: say));
        return result.Code == 0 && result.Output.IndexOf('{') is var start and >= 0 ? JsonSerializer.Deserialize(result.Output[start..], AgentJson.Default.UpdateAnswer)! : throw new AgentException($"Windows Update could not be asked: {result.Reason()}");
    }

    private static ToolResult PowerShell(string script, Tool.Streams streams) => Tool.RunWith(streams, Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
        "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));

    private static List<StoreApp> ReadStoreApps()
    {
        var result = PowerShell(StoreScript, new());
        return result.Code == 0 && result.Output.IndexOf('{') is var start and >= 0 ? StoreApps(JsonSerializer.Deserialize(result.Output[start..], AgentJson.Default.StoreAnswer)!.Apps, Text)
            : throw new AgentException($"The apps from the Microsoft Store could not be read: {result.Reason()}");
    }

    /// <summary>Users can have different versions of the same app. The newest one counts.</summary>
    /// <param name="text">Looks up a text in the resources of an app.</param>
    internal static List<StoreApp> StoreApps(IEnumerable<StorePackage> packages, Func<string, string?> text) =>
        [.. packages.GroupBy(p => p.Id).Select(g => g.MaxBy(p => Version.TryParse(p.Version, out var v) ? v : new())!).Select(p => new StoreApp(p.Id, NameOf(p, text), p.Version)).OrderBy(a => a.Id, StringComparer.Ordinal)];

    private static string NameOf(StorePackage package, Func<string, string?> text)
    {
        if (package.Folder is not { Length: > 0 } folder)
            return package.Package;
        try
        {
            var name = XDocument.Load(Path.Combine(folder, "AppxManifest.xml")).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Properties")?.Elements().FirstOrDefault(e => e.Name.LocalName == "DisplayName")?.Value.Trim();
            const string resource = "ms-resource:";
            if (name?.StartsWith(resource, StringComparison.OrdinalIgnoreCase) == true)
            {
                var key = name[resource.Length..];
                var address = key.StartsWith("//", StringComparison.Ordinal) ? key : $"//{package.Package}/{(key.Contains('/') ? key.TrimStart('/') : $"Resources/{key}")}";
                name = text($"@{{{Path.Combine(folder, "resources.pri")}?{resource}{address}}}")?.Trim();
            }
            return string.IsNullOrEmpty(name) ? package.Package : name;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            return package.Package;
        }
    }

    private static string? Text(string address)
    {
        var text = new char[512];
        return SHLoadIndirectString(address, text, (uint)text.Length, 0) == 0 ? new string(text, 0, Math.Max(0, Array.IndexOf(text, '\0'))) : null;
    }

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHLoadIndirectString(string source, [Out] char[] text, uint length, nint reserved);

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

    /// <summary>
    /// Windows gives a packaged program the folders of the packages it needs, but not when SYSTEM starts it by its path. Then winget
    /// ends at once with <see cref="PartMissing"/>, unless somebody installed the runtime of Visual C++. So these folders go on its
    /// path. Only an installation by Windows itself can write to them, or to the manifest that names them.
    /// </summary>
    internal static List<string> PartsOf(string program)
    {
        if (!Path.GetFileName(program).Equals("winget.exe", StringComparison.OrdinalIgnoreCase) || Path.GetDirectoryName(program) is not { } folder
            || Path.GetDirectoryName(folder) is not { } apps || Path.GetFileName(folder).Split('_') is not [_, _, var architecture, _, _])
            return [];
        try
        {
            return [.. from needed in XDocument.Load(Path.Combine(folder, "AppxManifest.xml")).Descendants().Where(e => e.Name.LocalName == "PackageDependency")
                       let name = needed.Attribute("Name")?.Value where name is not null && WingetId().IsMatch(name)
                       let newest = Directory.GetDirectories(apps, $"{name}_*_{architecture}__8wekyb3d8bbwe").MaxBy(d => Version.TryParse(Path.GetFileName(d).Split('_')[1], out var v) ? v : new())
                       where newest is not null select newest];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            return [];
        }
    }

    /// <summary>STATUS_DLL_NOT_FOUND: it never started.</summary>
    internal const int PartMissing = unchecked((int)0xC0000135);

    private static string WhyNot(ToolResult result) => result.Code == PartMissing
        ? "it doesn't start, because a part of Windows that it needs is missing. Installing the Microsoft Visual C++ Redistributable on this machine mostly helps." : result.Reason();

    private List<WingetPackage> Packages(string winget)
    {
        var result = run(winget, "list", "--source", "winget", "--accept-source-agreements", "--disable-interactivity");
        return ParseWinget(result.Output) is { Count: > 0 } packages || result.Code == 0 ? ParseWinget(result.Output) : throw new AgentException($"winget could not be asked: {WhyNot(result)}");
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
        static (List<T> Found, string? Problem) Try<T>(Func<List<T>> read)
        {
            try
            {
                return (read(), null);
            }
            catch (Exception e) when (e is AgentException or JsonException)
            {
                return ([], e.Message);
            }
        }
        say?.Invoke("Asking Windows Update what there is. That can take some minutes.");
        var (updates, problem) = Try(() => WindowsUpdates([]).Updates);
        // Many servers have no winget, such as Server Core. That is no problem: they only get the updates of Windows.
        (List<WingetPackage> packages, string? packagesProblem) = ([], null);
        if (Winget is { } winget)
        {
            say?.Invoke("Asking winget which programs have an update.");
            (packages, packagesProblem) = Try(() => Packages(winget));
        }
        var (storeApps, storeProblem) = Try(ReadStoreApps);
        // What can't be read now is not gone.
        var known = storeProblem is null ? storeApps : Found()?.StoreApps;
        File.WriteAllText(FoundPath, JsonSerializer.Serialize(new(DateTimeOffset.UtcNow, updates, packages, problem, packagesProblem, known, storeProblem, OperatingSystem.IsWindows() ? ReadUsers(Found()?.Users ?? []) : null), AgentJson.Default.FoundOnWindows));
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

    /// <summary>Windows only has the registry of a user at hand while they are signed in.</summary>
    [SupportedOSPlatform("windows")]
    private static List<UserPrograms> ReadUsers(List<UserPrograms> before)
    {
        List<UserPrograms> now = [];
        foreach (var sid in Registry.Users.GetSubKeyNames().Where(s => UserSid().IsMatch(s)))
        {
            try
            {
                using var list = Registry.Users.OpenSubKey($@"{sid}\SOFTWARE\{Uninstall}");
                // Users write this themselves, so there is an end to how much of it is taken.
                now.Add(new(sid, AccountOf(sid), [.. Programs(list).Take(500).Select(p => new UserProgram(Short(p.Key), Short(p.Name), Short(p.Version)))]));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
            {
                // They signed out just now. What was known stays.
            }
        }
        using var profiles = Registry.LocalMachine.OpenSubKey(CurrentVersion + @"\ProfileList");
        return Merge(now, before, profiles?.GetSubKeyNames() ?? []);
        static string Short(string text) => text.Length > 200 ? text[..200] : text;
    }

    /// <summary>Keeps what is known of who is signed out, as long as they have a profile on this machine.</summary>
    internal static List<UserPrograms> Merge(List<UserPrograms> now, List<UserPrograms> before, IReadOnlyCollection<string> profiles) =>
        [.. now.Concat(before.Where(b => !now.Exists(n => n.Sid == b.Sid) && profiles.Contains(b.Sid))).OrderBy(u => u.Sid, StringComparer.Ordinal)];

    [SupportedOSPlatform("windows")]
    private static string AccountOf(string sid)
    {
        try
        {
            return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
        }
        catch (Exception e) when (e is IdentityNotMappedException or Win32Exception or UnauthorizedAccessException)
        {
            // Without its domain at hand, Windows only knows the folder of the profile.
            using var profile = Registry.LocalMachine.OpenSubKey($@"{CurrentVersion}\ProfileList\{sid}");
            return Path.GetFileName(profile?.GetValue("ProfileImagePath") as string) is { Length: > 0 } folder ? folder : sid;
        }
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<(string Key, string Name, string Version)> Programs(RegistryKey? list)
    {
        foreach (var key in list?.GetSubKeyNames() ?? [])
        {
            using var program = list!.OpenSubKey(key);
            // What Windows itself hides in its list: parts of programs, and updates of them.
            if (program?.GetValue("DisplayName") is string name && name.Trim() != "" && program.GetValue("SystemComponent") is not 1 && program.GetValue("ParentKeyName") is null)
                yield return (key, name.Trim(), program.GetValue("DisplayVersion") as string ?? "");
        }
    }

    [SupportedOSPlatform("windows")]
    private static (string Name, string Version)[] Programs()
    {
        List<(string, string)> programs = [];
        foreach (var part in (string[])[@"SOFTWARE\", @"SOFTWARE\WOW6432Node\"])
        {
            using var list = Registry.LocalMachine.OpenSubKey(part + Uninstall);
            programs.AddRange(Programs(list).Select(p => (p.Name, p.Version)));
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
        else
            notes.AddRange(new[] { found.Problem, found.PackagesProblem, found.StoreProblem }.OfType<string>());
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
                // winget knows some of them too, and then it can change them.
                .. from a in found?.StoreApps ?? [] where !packages.Contains(a.Name) select new SoftwareItemReport(a.Id, a.Name, SoftwareForm.StoreApp) { Version = a.Version },
                .. from u in found?.Updates ?? [] select new SoftwareItemReport(u.Id, u.Title, SoftwareForm.SystemUpdate) { Available = u.Kb, IsSecurity = u.Security, IsManaged = true },
                // Last, because users decide what is in it, and Nexus only takes so many.
                .. from u in found?.Users ?? [] from p in u.Programs select new SoftwareItemReport($"{u.Sid}|{p.Key}", p.Name, SoftwareForm.UserApplication) { Version = p.Version, User = u.Account },
            ],
        };
    }

    // The last look, which is from just before a preview. Asking again takes minutes.
    public List<PlannedChange> Plan(WorkOrder order) => Plan(order, Found() ?? throw new AgentException("Updates were not looked up yet."));

    public string? LeftOut(WorkOrder order) => order is { Action: WorkAction.UpdateAll, SecurityOnly: false } && Found()?.PackagesProblem is { } problem ? $"Without programs from winget: {problem}" : null;

    internal List<PlannedChange> Plan(WorkOrder order, FoundOnWindows found)
    {
        // A broken winget doesn't keep Windows from its updates. But without any, "nothing to do" would be wrong.
        if (order.Action == WorkAction.UpdateAll && (found.Problem ?? (order.SecurityOnly || found.Updates.Count > 0 ? null : found.PackagesProblem)) is { } problem)
            throw new AgentException(problem);
        PlannedChange Update(WindowsUpdate u) => new(u.Id, u.Title, SoftwareForm.SystemUpdate, null, u.Kb) { IsSecurity = u.Security };
        PlannedChange To(WingetPackage p, string? version) => new(p.Id, p.Name, SoftwareForm.Application, p.Version, version);
        WingetPackage Installed(WorkTarget t) => found.Packages.Find(p => p.Id == t.Id) ?? throw new AgentException(found.PackagesProblem ?? $"winget doesn't know {t.Id} as installed for everyone on this machine.");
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
            throw new AgentException("This machine has no winget, so programs can't be installed from here. The updates of Windows don't need it.");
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
            say?.Invoke($"{(change.To is null ? "Removing" : change.From is null ? "Installing" : "Updating")} {change.Name}");
            string[] what = (change.From, change.To) switch
            {
                (_, null) => ["uninstall"],
                (null, var to) => ["install", "--scope", "machine", "--version", CheckedVersion(to), "--accept-package-agreements"],
                (_, var to) => ["upgrade", "--version", CheckedVersion(to), "--accept-package-agreements"],
            };
            var result = run(Winget ?? throw new AgentException("winget is not there."), [.. what, "--id", Checked(change.Id), "--exact", "--source", "winget", "--silent", "--accept-source-agreements", "--disable-interactivity"]);
            if (result.Code != 0)
            {
                problems.Add($"{change.Name}: winget ended with 0x{result.Code:X8}.");
                say?.Invoke(problems[^1]);
            }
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
    public void ShutDown() => run(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/s", "/t", "60", "/c", "Shutdown asked for in Sockless Nexus");

    private static string Checked(string id) => WingetId().IsMatch(id) ? id : throw new AgentException($"\"{id}\" is not an id of winget.");
    private static string CheckedVersion(string version) => WingetVersion().IsMatch(version) ? version : throw new AgentException($"\"{version}\" is not a version.");

    /// <summary>People, of this machine, a domain or Entra. Not services.</summary>
    [GeneratedRegex(@"^S-1-(?:5-21|12-1)(?:-[0-9]+)+\z")]
    private static partial Regex UserSid();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+\-]{0,127}\z")]
    private static partial Regex WingetId();

    [GeneratedRegex(@"^[vV]?[0-9][A-Za-z0-9._+\-]{0,63}(?: \([0-9]+\))?\z")]
    private static partial Regex WingetVersion();

    [GeneratedRegex(@"^(?<name>\S.*?)\s+(?<id>[A-Za-z0-9][A-Za-z0-9_+\-]*[A-Za-z][A-Za-z0-9_+\-]*(?:\.[A-Za-z0-9_+\-]+)+|[0-9A-Za-z][A-Za-z0-9_+\-]*(?:\.[A-Za-z0-9_+\-]*[A-Za-z][A-Za-z0-9_+\-]*)+)\s+(?<version>(?:[<>] )?[vV]?[0-9]\S*(?: \([0-9]+\))?|Unknown)(?:\s+(?<available>[vV]?[0-9]\S*(?: \([0-9]+\))?))?$")]
    private static partial Regex WingetLine();
}
