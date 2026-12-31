using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>The last look at Veeam, kept for the agent.</summary>
/// <param name="Problem">Why it failed. Then there is no server.</param>
internal sealed record FoundInVeeam(DateTimeOffset At, string? Problem, BackupServerReport? Server);

/// <summary>
/// Reads Veeam Backup &amp; Replication on this machine with its PowerShell module, which every edition has. Veeam only lets a Backup
/// Administrator use that, and the agent has no rights. So a task of Windows does it, under an account that an administrator of this
/// machine chose with <see cref="SetUpAsync"/>, and leaves what it found in a file. The agent only reads that file.
/// </summary>
internal static class VeeamReader
{
    private const string Product = "Veeam Backup & Replication", TaskName = "Sockless Nexus agent Veeam";
    internal const int MaxItems = 3000, NoModule = 3;
    private const long MaxFile = 16 * 1024 * 1024;

    /// <summary>The task runs every half hour, so after this it doesn't work any more.</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(3);
    private static string Folder => Path.Combine(AgentConfig.Folder, "veeam");
    private static string FoundPath => Path.Combine(Folder, "found.json");

    /// <summary>
    /// Always this same text, which only reads. Connecting, sessions, the server and the names of the cmdlets are in Veeam's PowerShell
    /// reference (version 13). It doesn't describe the objects for jobs, repositories and restore points; what is used of those was
    /// compared with published scripts that were tried on 12.3 and 13. All restore points are asked for at once, because asking for
    /// those of one backup can also give those of others. A replica is no backup.
    /// </summary>
    internal const string Script = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $WarningPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
        function Get-Time($time) { if ($null -ne $time -and $time.Year -gt 2000) { $time.ToUniversalTime().ToString('o') } }
        try { Import-Module Veeam.Backup.PowerShell -DisableNameChecking }
        catch { [Console]::Error.WriteLine($_.Exception.Message); exit 3 }
        try {
            Connect-VBRServer -Server localhost
            try {
                $version = $null
                if (Get-Command Get-VBRBackupServerInfo -ErrorAction SilentlyContinue) { $version = [string](Get-VBRBackupServerInfo).Build }

                $stores = @(foreach ($store in @(Get-VBRBackupRepository) + @(Get-VBRBackupRepository -ScaleOut | ForEach-Object { $_.Extent.Repository })) {
                    if ($null -eq $store) { continue }
                    $size = $null; $free = $null
                    try { $space = $store.GetContainer(); $size = [long]$space.CachedTotalSpace.InBytes; $free = [long]$space.CachedFreeSpace.InBytes } catch { }
                    if ($size -le 0 -or $free -lt 0) { $size = $null; $free = $null }
                    [pscustomobject]@{ id = [string]$store.Id; name = [string]$store.Name; detail = [string]$store.Description; sizeBytes = $size; freeBytes = $free
                        isOnline = $(if ($null -ne $store.IsUnavailable) { -not $store.IsUnavailable }) }
                })

                $last = @{}; $ended = @{}
                foreach ($session in @(Get-VBRBackupSession) + @(Get-VBRComputerBackupJobSession)) {
                    if ($null -eq $session) { continue }
                    $id = [string]$session.JobId
                    if (-not $last.ContainsKey($id) -or $session.CreationTime -gt $last[$id].CreationTime) { $last[$id] = $session }
                    if ([string]$session.Result -ne 'None' -and (-not $ended.ContainsKey($id) -or $session.CreationTime -gt $ended[$id].CreationTime)) { $ended[$id] = $session }
                }
                $seen = @{}
                $jobs = @(foreach ($job in @(Get-VBRComputerBackupJob) + @(Get-VBRBackupCopyJob) + @(Get-VBRJob)) {
                    if ($null -eq $job) { continue }
                    $id = [string]$job.Id
                    if ($seen.ContainsKey($id)) { continue }
                    $seen[$id] = $true
                    $result = [string]$job.LastResult
                    if ($ended.ContainsKey($id)) { $result = [string]$ended[$id].Result }
                    if ('Success', 'Warning', 'Failed' -notcontains $result) { $result = 'Unknown' }
                    $state = [string]$job.LastState; $ran = $null
                    if ($last.ContainsKey($id)) { $state = [string]$last[$id].State; $ran = Get-Time $last[$id].CreationTime }
                    $what = [string]$job.TypeToString
                    if (-not $what) { $what = [string]$job.Type }
                    [pscustomobject]@{ id = $id; name = [string]$job.Name; what = $what; result = $result; lastRunAt = $ran
                        isRunning = [bool]($state -and 'Stopped', 'Idle', 'None', 'ActionRequired' -notcontains $state)
                        isDisabled = [bool]($job.IsScheduleEnabled -eq $false -or $job.JobEnabled -eq $false) }
                })

                $kinds = @{}; $items = @{}
                foreach ($point in @(Get-VBRRestorePoint)) {
                    if ($null -eq $point) { continue }
                    $backup = [string]$point.BackupId
                    if (-not $kinds.ContainsKey($backup)) {
                        $kinds[$backup] = @('', '')
                        try { $of = $point.GetBackup(); $kinds[$backup] = @([string]$of.JobType, [string]$of.TypeToString) } catch { }
                    }
                    if ($kinds[$backup][0] -eq 'Replica') { continue }
                    $id = [string]$point.ObjectId
                    if (-not $items.ContainsKey($id)) { $items[$id] = @{ Newest = $point; Count = 0 } }
                    $items[$id].Count++
                    if ($point.CreationTime -gt $items[$id].Newest.CreationTime) { $items[$id].Newest = $point }
                }
                $found = @(foreach ($id in $items.Keys) {
                    $newest = $items[$id].Newest
                    [pscustomobject]@{ id = $id; name = [string]$newest.Name; what = $kinds[[string]$newest.BackupId][1]; lastAt = Get-Time $newest.CreationTime; count = $items[$id].Count; isDamaged = [bool]$newest.IsCorrupted }
                })
                [pscustomobject]@{ product = 'Veeam Backup & Replication'; version = $version; stores = $stores; jobs = $jobs; items = $found } | ConvertTo-Json -Depth 4 -Compress
            } finally { Disconnect-VBRServer }
        } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }
        """;

    /// <summary>The module of version 12 is for the PowerShell that is part of Windows. That of 13 refuses it, and needs PowerShell 7.</summary>
    private static IEnumerable<string> Shells => ((string[])[Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"PowerShell\7\pwsh.exe")]).Where(File.Exists);

    internal static BackupServerReport Look(Tool.Runner run, IEnumerable<string> shells)
    {
        var reason = "there is no PowerShell";
        foreach (var shell in shells)
        {
            var result = run(shell, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)));
            if (result.Code == 0 && result.Output.IndexOf('{') is var start and >= 0)
                return JsonSerializer.Deserialize(result.Output[start..], ProtocolJson.Default.BackupServerReport)! with { ReadAt = DateTimeOffset.UtcNow };
            reason = result.Reason();
            if (result.Code != NoModule)
                break; // it has the module, so another PowerShell would fail in the same way
            reason = $"its PowerShell module can't be used. Version 13 needs PowerShell 7. {reason}";
        }
        throw new AgentException($"Veeam could not be read: {reason}");
    }

    /// <summary>What the task does.</summary>
    /// <returns>What went wrong.</returns>
    public static string? LookAndKeep()
    {
        FoundInVeeam found;
        try
        {
            found = new(DateTimeOffset.UtcNow, null, Look(Tool.Run, Shells));
        }
        catch (Exception e) when (e is AgentException or JsonException)
        {
            found = new(DateTimeOffset.UtcNow, e.Message, null);
        }
        // The agent never finds half a file.
        File.WriteAllText(FoundPath + ".new", JsonSerializer.Serialize(found, AgentJson.Default.FoundInVeeam));
        File.Move(FoundPath + ".new", FoundPath, overwrite: true);
        return found.Problem;
    }

    public static AgentReport Add(AgentReport report) => Add(report, FoundPath, DateTimeOffset.UtcNow);

    /// <param name="path">Not there on a machine where nobody set this up.</param>
    internal static AgentReport Add(AgentReport report, string path, DateTimeOffset now)
    {
        if (!File.Exists(path))
            return report;
        var (server, problem) = ((BackupServerReport?)null, (string?)null);
        try
        {
            if (new FileInfo(path).Length > MaxFile)
                throw new IOException("the file is too large");
            var found = JsonSerializer.Deserialize(File.ReadAllText(path), AgentJson.Default.FoundInVeeam);
            (server, problem) = (found?.Server, found?.Problem);
            if (found is not null && now - found.At > MaxAge)
                problem = $"Veeam was last read at {found.At.UtcDateTime:yyyy-MM-dd HH:mm} UTC. Look at the task \"{TaskName}\" in the Task Scheduler of this machine. The password of its account may have changed.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            problem = $"What was read from Veeam can't be used: {e.Message}";
        }
        if (server?.Items.Count > MaxItems)
        {
            problem ??= $"Veeam has backups of {server.Items.Count} machines. Only the {MaxItems} newest are reported.";
            server = server with { Items = [.. server.Items.OrderByDescending(i => i.LastAt).Take(MaxItems)] };
        }
        return report with { Backups = server ?? new(Product), Problems = problem is null ? report.Problems : [.. report.Problems, problem] };
    }

    // ---- The task ----

    /// <summary>Makes the task. Windows itself asks for the password and keeps it, so it never passes through here.</summary>
    [SupportedOSPlatform("windows")]
    public static async Task<string> SetUpAsync(string account, CancellationToken ct)
    {
        if (AgentConfig.Load() is null || Environment.ProcessPath?.Equals(Installer.InstalledProgram, StringComparison.OrdinalIgnoreCase) != true)
            throw new AgentException($"Install the agent first, and then run this with the installed program: \"{Installer.InstalledProgram}\"");
        var (name, sid) = Find(account);
        Directory.CreateDirectory(Folder);
        File.Delete(FoundPath);
        // It may only write here, and still can't read the credential of the agent, which is one folder up.
        Installer.Must("icacls.exe", Folder, "/inheritance:r", "/grant:r", "*S-1-5-32-544:(OI)(CI)F", "*S-1-5-18:(OI)(CI)F", $"{Installer.WindowsAccount}:(OI)(CI)R", $"*{sid}:(OI)(CI)M");
        using (var process = Process.Start(new ProcessStartInfo("schtasks.exe", ["/create", "/f", "/tn", TaskName, "/tr", $"\"{Installer.InstalledProgram}\" read-veeam", "/sc", "minute", "/mo", "30", "/ru", name, "/rp", "*", "/rl", "highest"]))!)
        {
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0)
                throw new AgentException("Windows didn't make the task. Is the password right?");
        }
        Installer.Must("schtasks.exe", "/run", "/tn", TaskName);
        Console.WriteLine("Reading Veeam for the first time. That can take some minutes.");
        for (var since = Stopwatch.StartNew(); since.Elapsed < TimeSpan.FromMinutes(10); await Task.Delay(TimeSpan.FromSeconds(2), ct))
            if (File.Exists(FoundPath))
            {
                var found = Add(new(), FoundPath, DateTimeOffset.UtcNow);
                return found.Problems is [var problem, ..] ? throw new AgentException(problem)
                    : $"Done. It found {found.Backups!.Jobs.Count} jobs and backups of {found.Backups.Items.Count} machines. Nexus shows them after the next report.";
            }
        throw new AgentException($"Nothing came yet. Look at the task \"{TaskName}\" in the Task Scheduler. The account needs the right to log on as a batch job, which administrators of this machine have.");
    }

    [SupportedOSPlatform("windows")]
    private static (string Name, string Sid) Find(string account)
    {
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
            return (((NTAccount)sid.Translate(typeof(NTAccount))).Value, sid.Value); // as Windows writes it, and not as it was typed
        }
        catch (Exception e) when (e is IdentityNotMappedException or ArgumentException or SystemException)
        {
            throw new AgentException($"Windows doesn't know the account {account}. Write it as SERVER\\name or DOMAIN\\name.");
        }
    }

    public static void Remove()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Installer.Run("schtasks.exe", "/delete", "/f", "/tn", TaskName);
        if (Directory.Exists(Folder))
            Directory.Delete(Folder, recursive: true);
    }
}
