using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>As the script below writes it.</summary>
/// <param name="Policies">Those that are on and forbid something, by the name of their value in the registry.</param>
/// <param name="FreeGb">On the drive of Windows.</param>
/// <param name="HasGamingService">Its service is there and not disabled. Null when that could not be read.</param>
/// <param name="Problems">What could not be read.</param>
internal sealed record TroubleFacts(List<AppState> Apps, List<BrokenApp> Broken, List<FailedApp> Failures, List<string> ServicesOff, List<string> Policies, double? FreeGb, bool? HasGamingService, List<string> Problems);

/// <param name="Users">The SIDs of who has it installed.</param>
/// <param name="CanRemove">Windows lets users remove it.</param>
internal sealed record AppState(string Id, List<string> Users, bool CanRemove = false);
internal sealed record BrokenApp(string Id, string Status);

/// <param name="Event">Which event of Windows said so.</param>
/// <param name="Package">Its full name, or only the name.</param>
/// <param name="Code">An HRESULT. Null for a conflict between two copies.</param>
/// <param name="InUseBy">The full names of the apps that have to be closed first.</param>
internal sealed record FailedApp(int Event, string Package, int? Code, DateTimeOffset At, List<string>? InUseBy = null);

/// <summary>
/// Why apps on Windows may not be updated. It only reads what Windows already knows: the state of its packages, its log of installations,
/// its services and policies. It never asks the Store, and repairs nothing.
/// </summary>
internal static partial class WindowsTroubles
{
    /// <summary>
    /// Always this same text, without input. Each part may fail by itself, and then says so. The events are those of AppXDeploymentServer:
    /// 404 is a failure, and 407 to 410 say that a copy from the Store and another one are in each other's way. They name neither files nor people.
    /// </summary>
    public const string Script = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
        $facts = [ordered]@{ Apps = @(); Broken = @(); Failures = @(); ServicesOff = @(); Policies = @(); FreeGb = $null; HasGamingService = $null; Problems = @() }
        function Read-Part($what, [scriptblock] $read) { try { . $read } catch { $facts.Problems += "$what could not be read: $($_.Exception.Message)" } }
        Read-Part 'The state of the apps' {
            if (Get-Command Get-AppxPackage -ErrorAction Ignore) {
                $all = @(Get-AppxPackage -AllUsers | Where-Object { "$($_.SignatureKind)" -eq 'Store' -and -not $_.IsResourcePackage })
                $facts.Broken = @($all | Where-Object { "$($_.Status)" -match 'LicenseIssue|Modified|Tampered|Disabled|PackageOffline|DependencyIssue|DataOffline|NotAvailable|NeedsRemediation' } |
                    ForEach-Object { [pscustomobject]@{ Id = $_.PackageFamilyName; Status = "$($_.Status)" } })
                $facts.Apps = @($all | Where-Object { -not $_.IsFramework } | ForEach-Object {
                    [pscustomobject]@{ Id = $_.PackageFamilyName; CanRemove = -not $_.NonRemovable; Users = @($_.PackageUserInformation | Where-Object { "$($_.InstallState)" -like 'Installed*' } | ForEach-Object { "$($_.UserSecurityId.Sid)" }) }
                })
            }
        }
        Read-Part 'The log of installed apps' {
            $log = 'Microsoft-Windows-AppXDeploymentServer/Operational'
            if (Get-WinEvent -ListLog $log -ErrorAction Ignore) {
                $events = @(Get-WinEvent -FilterHashtable @{ LogName = $log; Id = 404, 407, 408, 409, 410; StartTime = [DateTime]::Now.AddDays(-14) } -MaxEvents 300 -ErrorAction SilentlyContinue -ErrorVariable wrong)
                if ($events.Count -eq 0 -and $wrong -and "$($wrong[0].FullyQualifiedErrorId)" -notlike 'NoMatchingEventsFound*') { throw $wrong[0] }
                $facts.Failures = @($events | ForEach-Object {
                    $isFailure = $_.Id -eq 404
                    $code = if ($isFailure) { [BitConverter]::ToInt32([BitConverter]::GetBytes([long]$_.Properties[2].Value), 0) } else { $null }
                    $package = "$($_.Properties[[int]$isFailure].Value)"
                    # The text is in the language of the machine, but the names in it are not.
                    $users = @(if ($code -eq 0x80073D02) { [regex]::Matches("$($_.Properties[0].Value)", '[A-Za-z0-9.\-]+_[0-9.]+_[a-z0-9]+_[A-Za-z0-9.\-~]*_[a-z0-9]{13}') | ForEach-Object { $_.Value } | Where-Object { $_ -ne $package } | Select-Object -Unique })
                    [pscustomobject]@{ Event = $_.Id; Package = $package; Code = $code; InUseBy = $users; At = $_.TimeCreated.ToUniversalTime().ToString('o') }
                })
            }
        }
        Read-Part 'The services for updates' {
            $facts.ServicesOff = @(Get-Service AppXSvc, ClipSVC, InstallService, LicenseManager, wuauserv, BITS -ErrorAction Ignore | Where-Object { "$($_.StartType)" -eq 'Disabled' } | ForEach-Object { $_.Name })
            $facts.HasGamingService = @(Get-Service GamingServices -ErrorAction Ignore | Where-Object { "$($_.StartType)" -ne 'Disabled' }).Count -gt 0
        }
        Read-Part 'The policies for apps' {
            $facts.Policies = @(foreach ($policy in @('Windows\Appx', 'BlockNonAdminUserInstall', 1), @('WindowsStore', 'RemoveWindowsStore', 1), @('WindowsStore', 'DisableStoreApps', 0), @('WindowsStore', 'AutoDownload', 2)) {
                $key = Get-Item -LiteralPath "HKLM:\SOFTWARE\Policies\Microsoft\$($policy[0])" -ErrorAction Ignore
                if ($key -and $null -ne $key.GetValue($policy[1]) -and $key.GetValue($policy[1]) -eq $policy[2]) { $policy[1] }
            })
        }
        Read-Part 'The free space' { $facts.FreeGb = [Math]::Round((New-Object IO.DriveInfo $env:SystemDrive).AvailableFreeSpace / 1GB, 1) }
        [pscustomobject]$facts | ConvertTo-Json -Depth 5 -Compress
        """;

    private const string Store = "Microsoft.WindowsStore_8wekyb3d8bbwe", GamingServices = "Microsoft.GamingServices_8wekyb3d8bbwe";

    /// <summary>The launcher of Minecraft, Minecraft for Windows and its preview, and the Xbox app.</summary>
    private static readonly string[] _games = ["Microsoft.4297127D64EC6_8wekyb3d8bbwe", "Microsoft.MinecraftUWP_8wekyb3d8bbwe", "Microsoft.MinecraftWindowsBeta_8wekyb3d8bbwe", "Microsoft.GamingApp_8wekyb3d8bbwe"];

    /// <summary>A newer version was there already, so nothing is wrong.</summary>
    private const int NewerThere = unchecked((int)0x80073D06);
    private const double LittleGb = 5;
    private const int MaxOfKind = 30;

    /// <param name="programs">Installed for everyone.</param>
    /// <param name="account">The name of who has a SID.</param>
    public static List<SoftwareTrouble> Find(TroubleFacts facts, IEnumerable<(string Name, string Version)> programs, List<StoreApp> apps, List<UserPrograms> users, Func<string, string> account)
    {
        // Windows doesn't always write a name with the same capitals.
        var names = apps.DistinctBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(a => a.Id, a => a.Name, StringComparer.OrdinalIgnoreCase);
        string NameOf(string id) => names.GetValueOrDefault(id) ?? id.Split('_')[0];
        var owners = facts.Apps.GroupBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.SelectMany(a => a.Users).Where(IsPerson).ToHashSet(), StringComparer.OrdinalIgnoreCase);
        List<SoftwareTrouble> found = [.. Twice([.. programs], apps, users, owners).Distinct().Take(MaxOfKind)];

        found.AddRange(facts.Broken.Distinct().Take(MaxOfKind).Select(b => new SoftwareTrouble(TroubleKind.Broken, NameOf(b.Id)) { Detail = b.Status }));
        found.AddRange(facts.Failures.Where(f => f.Code != NewerThere).GroupBy(f => (Name: NameOf(FamilyOf(f.Package)), f.Code)).Select(g => new SoftwareTrouble(g.Key.Code is null ? TroubleKind.OtherCopy : TroubleKind.Failed, g.Key.Name)
        {
            Code = g.Key.Code is { } code ? $"0x{code:X8}" : null, Detail = g.Key.Code is not { } why ? null : g.MaxBy(f => f.At)!.InUseBy is { Count: > 0 } users ? InUse(users.Select(u => NameOf(FamilyOf(u)))) : new Win32Exception(why).Message, LastAt = g.Max(f => f.At), Times = g.Count(),
        }).OrderByDescending(t => t.LastAt).Take(MaxOfKind));
        found.AddRange(facts.ServicesOff.Select(s => new SoftwareTrouble(TroubleKind.ServiceOff, s)));
        found.AddRange(facts.Policies.Select(p => new SoftwareTrouble(TroubleKind.Policy, p)));
        if (Array.Find(_games, g => owners.TryGetValue(g, out var players) && players.Count > 0) is { } game && (!owners.ContainsKey(GamingServices) || facts.HasGamingService == false))
            found.Add(new(TroubleKind.NoGamingServices, NameOf(game)));
        // A machine without the Store, such as a server, is meant to be like that.
        if (owners.TryGetValue(Store, out var have) && have.Count > 0)
            found.AddRange(owners.Values.SelectMany(o => o).Distinct().Where(s => !have.Contains(s)).Order(StringComparer.Ordinal).Take(MaxOfKind).Select(s => new SoftwareTrouble(TroubleKind.NoStore, "Microsoft Store") { User = account(s) }));
        if (facts.FreeGb < LittleGb)
            found.Add(new(TroubleKind.DiskFull, "Windows") { Detail = string.Create(CultureInfo.InvariantCulture, $"{facts.FreeGb:0.0} GB free") });
        return found;
    }

    /// <summary>
    /// Adds who has an app, as far as it can be removed for them. Without the Store or winget a user could hardly get anything back, so
    /// those are never removed from here.
    /// </summary>
    public static List<StoreApp> WithOwners(List<StoreApp> apps, TroubleFacts? facts, Func<string, string> account)
    {
        var owners = (facts?.Apps ?? []).ToLookup(a => a.Id, StringComparer.OrdinalIgnoreCase);
        return [.. apps.Select(a => a with
        {
            Owners = a.Id is Store or "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe" || !owners[a.Id].Any() || owners[a.Id].Any(o => !o.CanRemove) ? null
                : [.. owners[a.Id].SelectMany(o => o.Users).Where(IsPerson).Distinct().Order(StringComparer.Ordinal).Select(s => new SoftwareOwner(s, account(s)))],
        })];
    }

    /// <summary>Nexus cuts off long texts, so this ends before that.</summary>
    private static string InUse(IEnumerable<string> apps)
    {
        var names = apps.Distinct().ToList();
        var text = $"In use by {names[0]}";
        for (var i = 1; i < names.Count; i++)
        {
            if (text.Length + names[i].Length > 170)
                return $"{text} and {names.Count - i} more";
            text += $", {names[i]}";
        }
        return text;
    }

    /// <summary>Not the accounts that Windows makes for itself, such as the guest.</summary>
    private static bool IsPerson(string sid) => WindowsSoftware.UserSid().IsMatch(sid) && sid[(sid.LastIndexOf('-') + 1)..] is not ("501" or "503" or "504");

    /// <summary>A full name is name_version_architecture_resource_publisher.</summary>
    private static string FamilyOf(string package) => package.Split('_') is [var name, _, _, _, var publisher] ? $"{name}_{publisher}" : package;

    /// <summary>Only copies that the same person gets to see. What one user has is no second copy for another.</summary>
    private static IEnumerable<SoftwareTrouble> Twice(List<(string Name, string Version)> programs, List<StoreApp> apps, List<UserPrograms> users, Dictionary<string, HashSet<string>> owners)
    {
        // A web app of a browser is no copy: it has nothing to update, and is in nobody's way.
        users = [.. users.Select(u => u with { Programs = [.. u.Programs.Where(p => !p.IsWebApp)] })];
        static string With(string version) => version == "" ? "" : $" {version}";
        foreach (var app in apps.Where(a => !a.Id.StartsWith("Microsoft.MicrosoftEdge", StringComparison.Ordinal))) // Windows brings that one in two parts
        {
            foreach (var program in programs.Where(p => IsSame(app, p.Name)))
                yield return new(TroubleKind.InstalledTwice, app.Name) { Detail = $"{app.Version} from the Microsoft Store, and \"{program.Name}\"{With(program.Version)} for everyone" };
            foreach (var user in users.Where(u => !owners.TryGetValue(app.Id, out var have) || have.Contains(u.Sid)))
                foreach (var program in user.Programs.Where(p => IsSame(app, p.Name)))
                    yield return new(TroubleKind.InstalledTwice, app.Name) { User = user.Account, Detail = $"{app.Version} from the Microsoft Store, and \"{program.Name}\"{With(program.Version)} only for this user" };
        }
        foreach (var user in users)
        {
            foreach (var own in user.Programs)
                foreach (var program in programs.Where(p => p.Name.Equals(own.Name, StringComparison.OrdinalIgnoreCase)))
                    yield return new(TroubleKind.InstalledTwice, own.Name) { User = user.Account, Detail = $"{own.Version} only for this user, and {program.Version} for everyone".Trim() };
            foreach (var same in user.Programs.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                yield return new(TroubleKind.InstalledTwice, same.Key) { User = user.Account, Detail = $"{string.Join(" and ", same.Select(p => p.Version))}, both only for this user" };
        }
    }

    /// <summary>
    /// The Store often has a longer name, such as "Spotify Music" for "Spotify". That counts when the package itself is called like that too.
    /// The other way around would take "Python Launcher" for Python.
    /// </summary>
    internal static bool IsSame(StoreApp app, string program)
    {
        var (store, other) = (Words(app.Name), Words(program));
        // Only one of them may have its version in its name. When both do, versions can live side by side.
        if (!store.Exists(IsVersion) || !other.Exists(IsVersion))
        {
            store.RemoveAll(IsVersion);
            other.RemoveAll(IsVersion);
        }
        if (other.Sum(w => w.Length) < 4)
            return false;
        if (store.SequenceEqual(other))
            return true;
        var package = app.Id.Split('_')[0];
        return store.Count > other.Count && store.Take(other.Count).SequenceEqual(other) && package[(package.IndexOf('.') + 1)..].Replace(".", "").StartsWith(string.Concat(other), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVersion(string word) => word.Contains('.');

    private static List<string> Words(string name) => [.. Word().Matches(Kind().Replace(name.ToLowerInvariant(), " ")).Select(m => m.Value).Select(w => char.IsDigit(w[0]) && w.Split('.') is [var major, var minor, ..] ? $"{major}.{minor}" : w.Replace(".", ""))];

    [GeneratedRegex(@"\d+(?:\.\d+)+|[\p{L}\p{N}]+")]
    private static partial Regex Word();

    [GeneratedRegex(@"\b(?:x64|x86|arm64|64-bit|32-bit)\b")]
    private static partial Regex Kind();
}
