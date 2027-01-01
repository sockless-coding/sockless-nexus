# Finds out whether SYSTEM can update apps from the Microsoft Store, before the agent gets such an action. It answers:
#   1. Can SYSTEM ask the Store for updates, and does asking already start them?
#   2. Can it update one app, and does its version change?
#   3. With -All: does the scan that is meant for managed machines update apps?
# It UPDATES APPS. Only for a Windows machine that is thrown away afterwards, such as a VM with a snapshot, with apps that are out of date.
# Run it in Windows PowerShell as administrator: .\dev\try-store-updates.ps1 -ThrowawayMachine [-App <package family name>] [-All]
param([switch] $ThrowawayMachine, [string] $App = '', [switch] $All, [string] $WorkFolder = '')
$ErrorActionPreference = 'Stop'

function Get-Versions {
    $versions = @{}
    Get-AppxPackage -AllUsers | Where-Object { "$($_.SignatureKind)" -eq 'Store' -and -not $_.IsFramework } | ForEach-Object {
        if (-not $versions[$_.PackageFamilyName] -or [version]$_.Version -gt [version]$versions[$_.PackageFamilyName]) { $versions[$_.PackageFamilyName] = "$($_.Version)" }
    }
    $versions
}

function Get-Changes($before) {
    $now = Get-Versions
    @($now.Keys | Where-Object { $before[$_] -ne $now[$_] } | Sort-Object | ForEach-Object { "$($_): $($before[$_]) -> $($now[$_])" })
}

if (-not $WorkFolder) {
    if (-not $ThrowawayMachine) { throw 'This updates apps. Run it only on a machine that is thrown away afterwards, with -ThrowawayMachine.' }
    if ($PSVersionTable.PSEdition -eq 'Core') { throw 'Run this in Windows PowerShell (powershell.exe). PowerShell 7 cannot use this part of Windows.' }
    if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole('Administrators')) { throw 'Run this as administrator.' }
    if ($App -and $App -notmatch '^[A-Za-z0-9.\-]+_[a-z0-9]{13}$') { throw 'That is not a package family name.' }

    $folder = Join-Path $env:ProgramData "nexus-store-trial-$([Guid]::NewGuid().ToString('N'))"
    $null = New-Item -ItemType Directory $folder
    Copy-Item -LiteralPath $PSCommandPath (Join-Path $folder 'trial.ps1')
    $log = Join-Path $folder 'log.txt'
    $arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$folder\trial.ps1`" -WorkFolder `"$folder`""
    if ($App) { $arguments += " -App $App" }
    if ($All) { $arguments += ' -All' }
    $task = "Nexus Store trial $([Guid]::NewGuid().ToString('N'))"
    $null = Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument $arguments) `
        -Principal (New-ScheduledTaskPrincipal -UserId SYSTEM -RunLevel Highest) -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 45) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries)
    try {
        Start-ScheduledTask $task
        $shown = 0
        do {
            Start-Sleep 2
            $isDone = (Get-ScheduledTask $task).State -ne 'Running'
            $lines = @(Get-Content -LiteralPath $log -ErrorAction Ignore)
            if ($lines.Count -gt $shown) { $lines[$shown..($lines.Count - 1)]; $shown = $lines.Count }
        } until ($isDone)
        if ($lines -notcontains 'END') { Write-Warning "It stopped halfway, with code $((Get-ScheduledTaskInfo $task).LastTaskResult)." }
    }
    finally {
        Unregister-ScheduledTask $task -Confirm:$false
    }
    Write-Host "Kept in $log"
    return
}

# From here on: as SYSTEM, started by the task above.
function Say($text) { Add-Content -LiteralPath (Join-Path $WorkFolder 'log.txt') -Value $text -Encoding UTF8 }

Add-Type -AssemblyName System.Runtime.WindowsRuntime
$control = 'Windows.ApplicationModel.Store.Preview.InstallControl'
$null = [Windows.ApplicationModel.Store.Preview.InstallControl.AppInstallManager, Windows.ApplicationModel.Store.Preview, ContentType = WindowsRuntime]
$asTask = [WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1

# Others report that these calls can hang as SYSTEM, so none is waited for without an end.
function Wait-Operation($operation, [type] $type, $seconds) {
    $waiting = $asTask.MakeGenericMethod($type).Invoke($null, @($operation))
    if (-not $waiting.Wait($seconds * 1000)) { throw "no answer within $seconds seconds" }
    $waiting.Result
}

function Get-State($item) {
    $status = $item.GetCurrentStatus()
    "$($status.InstallState), $([int]$status.PercentComplete)%, $($status.DownloadSizeInBytes) bytes$(if ($status.ErrorCode) { ", $($status.ErrorCode.Message)" })"
}

function Get-Reason($problem) {
    $exception = $problem.Exception
    while ($exception.InnerException) { $exception = $exception.InnerException }
    "$($exception.Message) (0x$($exception.HResult.ToString('X8')))"
}

Say "Runs as $([Security.Principal.WindowsIdentity]::GetCurrent().Name) on Windows $([Environment]::OSVersion.Version)"
$item = "$control.AppInstallItem" -as [type]
$manager = $null
$found = @()

Say ''
Say '1. Asking the Store, without installing'
$before = Get-Versions
Say "$($before.Count) apps from the Store"
try {
    $manager = New-Object "$control.AppInstallManager"
    $options = New-Object "$control.AppUpdateOptions"
    $options.AutomaticallyDownloadAndInstallUpdateIfFound = $false
    $options.AllowForcedAppRestart = $false
    $list = [Collections.Generic.IReadOnlyList`1].MakeGenericType($item)
    $found = @(Wait-Operation $manager.SearchForAllUpdatesAsync('', 'Sockless.Nexus.Trial', $options) $list 180)
    Say "Found $($found.Count):"
    foreach ($one in $found) { Say "  $($one.PackageFamilyName): $(Get-State $one)" }
    Start-Sleep 45
    Say 'After 45 seconds, when nothing should have moved:'
    foreach ($one in $found) { Say "  $($one.PackageFamilyName): $(Get-State $one)" }
    $changes = Get-Changes $before
    Say "RESULT 1: asking works. Versions that changed by it: $(if ($changes) { $changes -join '; ' } else { 'none' })"
}
catch { Say "RESULT 1: failed: $(Get-Reason $_)" }

Say ''
Say '2. Updating one app'
$before = Get-Versions
if (-not $App -and $found.Count -gt 0) { $App = $found[0].PackageFamilyName }
if (-not $manager) { Say 'RESULT 2: not tried, because the Store could not be used at all.' }
elseif (-not $App) { Say 'RESULT 2: not tried, because nothing has an update. Use a machine with older apps.' }
else {
    try {
        Say "$App is at $($before[$App])"
        $one = Wait-Operation $manager.UpdateAppByPackageFamilyNameAsync($App) $item 180
        if (-not $one) { Say 'RESULT 2: the Store says that there is nothing to update.' }
        else {
            $last = ''
            $end = [DateTime]::Now.AddMinutes(10)
            do {
                Start-Sleep 5
                $state = Get-State $one
                if ($state -ne $last) { Say "  $state"; $last = $state }
                $isOver = "$($one.GetCurrentStatus().InstallState)" -in 'Completed', 'Error', 'Canceled'
            } until ($isOver -or [DateTime]::Now -gt $end)
            $changes = Get-Changes $before
            Say "RESULT 2: ended as $state. Versions that changed: $(if ($changes) { $changes -join '; ' } else { 'none' })"
        }
    }
    catch { Say "RESULT 2: failed: $(Get-Reason $_)" }
}

if ($All) {
    Say ''
    Say '3. The scan for managed machines'
    $before = Get-Versions
    try {
        $answer = Get-CimInstance -Namespace 'root\cimv2\mdm\dmmap' -ClassName 'MDM_EnterpriseModernAppManagement_AppManagement01' | Invoke-CimMethod -MethodName UpdateScanMethod
        Say "It answered $($answer.ReturnValue). Waiting for a first change, at most 10 minutes."
        $end = [DateTime]::Now.AddMinutes(10)
        do { Start-Sleep 10; $changes = Get-Changes $before } until ($changes -or [DateTime]::Now -gt $end)
        Say "RESULT 3: versions that changed: $(if ($changes) { $changes -join '; ' } else { 'none' })"
    }
    catch { Say "RESULT 3: failed: $(Get-Reason $_)" }
}
Say 'END'
