# Finds out whether SYSTEM can update a program that one user installed for themselves, before the agent gets such an action. It answers:
#   1. Can SYSTEM start something in the session of a signed-in user, without the rights of an administrator?
#   2. Does winget tell there which programs of this user have an update, and which version?
#   3. Does updating one work without questions, and does its version change?
# It UPDATES ONE PROGRAM. Only for a Windows machine that is thrown away afterwards, such as a VM with a snapshot.
#
# First sign in as the user, and install something old, not as administrator, such as:
#   winget install --id Microsoft.VisualStudioCode --exact --source winget --scope user --version <one of: winget show --id Microsoft.VisualStudioCode --versions>
# Stay signed in, and run this as administrator: .\dev\try-user-updates.ps1 -ThrowawayMachine [-Id <id in winget>] [-Account <PC\user>]
# Watch the screen meanwhile: does a window or a question appear? Then go back to the snapshot, and do it again while the program is open.
param([switch] $ThrowawayMachine, [string] $Id = '', [string] $Account = '', [ValidateSet('', 'System', 'User')] [string] $Phase = '', [string] $Folder = '', [string] $Version = '')
$ErrorActionPreference = 'Stop'
$idForm = '^[A-Za-z0-9][A-Za-z0-9._+\-]{0,127}\z'
$versionForm = '^[vV]?[0-9][A-Za-z0-9._+\-]{0,63}(?: \([0-9]+\))?\z'
$powershell = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"

# ---- As the user, without the rights of an administrator. Without an id it only lists.
if ($Phase -eq 'User') {
    [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $answer = [ordered]@{
        Account = $identity.Name; Session = (Get-Process -Id $PID).SessionId
        IsElevated = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        Code = $null; Output = @(); Problem = $null
    }
    try {
        $common = '--source', 'winget', '--scope', 'user', '--accept-source-agreements', '--disable-interactivity'
        if ($Id) { $answer.Output = @(& winget.exe upgrade --id $Id --exact --version $Version --silent --accept-package-agreements @common | ForEach-Object { "$_" }) }
        else { $answer.Output = @(& winget.exe list --upgrade-available @common | ForEach-Object { "$_" }) }
        $answer.Code = $LASTEXITCODE
    }
    catch { $answer.Problem = "$($_.Exception.Message)" }
    # Under another name first, so that nobody reads half of it.
    $file = Join-Path $Folder $(if ($Id) { 'update.json' } else { 'list.json' })
    [IO.File]::WriteAllText("$file.part", ($answer | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))
    Move-Item -LiteralPath "$file.part" $file
    return
}

# ---- As SYSTEM, started by the last part of this file.
if ($Phase -eq 'System') {
    function Say($text) { Add-Content -LiteralPath (Join-Path $Folder 'log.txt') -Value $text -Encoding UTF8 }

    # The same list that the agent reads.
    function Get-Programs($sid) {
        $programs = @{}
        Get-ChildItem "Registry::HKEY_USERS\$sid\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall" -ErrorAction Ignore | ForEach-Object {
            if ($_.GetValue('DisplayName')) { $programs[$_.PSChildName] = "$($_.GetValue('DisplayName')) $($_.GetValue('DisplayVersion'))" }
        }
        $programs
    }

    # Starts the part above in the session of the user, and waits for its answer. What comes back is written by that user, so it is only shown and compared.
    function Invoke-AsUser($sid, $more, $file, $seconds) {
        $task = "Nexus user trial $([Guid]::NewGuid().ToString('N'))"
        $out = Join-Path $Folder 'user'
        Remove-Item -LiteralPath "$out\$file" -ErrorAction Ignore
        $arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$Folder\trial.ps1`" -Phase User -Folder `"$out`" $more"
        $null = Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute $powershell -Argument $arguments) -Principal (New-ScheduledTaskPrincipal -UserId $sid -LogonType Interactive -RunLevel Limited) `
            -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 15) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries)
        try {
            Start-ScheduledTask $task
            $end = [DateTime]::Now.AddSeconds($seconds)
            while (-not (Test-Path -LiteralPath "$out\$file")) {
                if ([DateTime]::Now -gt $end) { throw "no answer within $seconds seconds. The task is $((Get-ScheduledTask $task).State), with code 0x$((Get-ScheduledTaskInfo $task).LastTaskResult.ToString('X8')). Is a question on the screen?" }
                Start-Sleep 1
            }
            Get-Content -Raw -Encoding UTF8 -LiteralPath "$out\$file" | ConvertFrom-Json
        }
        finally {
            Stop-ScheduledTask $task -ErrorAction Ignore
            Unregister-ScheduledTask $task -Confirm:$false
        }
    }

    try {
        Say "Runs as $([Security.Principal.WindowsIdentity]::GetCurrent().Name) on Windows $([Environment]::OSVersion.Version)"
        $users = @(Get-CimInstance Win32_Process -Filter "Name='explorer.exe'" | ForEach-Object { (Invoke-CimMethod $_ -MethodName GetOwnerSid).Sid } | Where-Object { $_ -match '^S-1-(5-21|12-1)(-[0-9]+)+$' } | Sort-Object -Unique |
            ForEach-Object { [pscustomobject]@{ Sid = $_; Name = (New-Object Security.Principal.SecurityIdentifier $_).Translate([Security.Principal.NTAccount]).Value } })
        Say "Signed in: $($users.Name -join ', ')"
        $chosen = @($users | Where-Object { -not $Account -or $_.Name -eq $Account })
        if ($chosen.Count -ne 1) { throw 'choose one signed-in user with -Account.' }
        $user = $chosen[0]
        $null = & "$env:SystemRoot\System32\icacls.exe" "$Folder\user" /grant "*$($user.Sid):(OI)(CI)M"
        if ($LASTEXITCODE -ne 0) { throw 'the user could not be given a folder for the answers.' }

        Say ''
        Say "1. Starting something as $($user.Name)"
        $list = Invoke-AsUser $user.Sid '' 'list.json' 180
        Say "RESULT 1: it ran as $($list.Account) in session $($list.Session), $(if ($list.IsElevated) { 'WITH the rights of an administrator, which must not be' } else { 'without the rights of an administrator' })."

        Say ''
        Say '2. Asking winget there'
        if ($list.Problem) { throw "winget could not be started: $($list.Problem)" }
        # As the agent reads it: the end of a line is an id, the version and the new one.
        $updates = @($list.Output | ForEach-Object { if ($_.TrimEnd() -match '\s(?<id>[A-Za-z0-9][A-Za-z0-9_+\-]*(?:\.[A-Za-z0-9_+\-]+)+)\s+(?:(?:[<>] )?[vV]?[0-9]\S*(?: \([0-9]+\))?|Unknown)\s+(?<to>[vV]?[0-9]\S*(?: \([0-9]+\))?)$') { [pscustomobject]@{ Id = $Matches.id; To = $Matches.to; Line = $_.Trim() } } })
        foreach ($one in $updates) { Say "  $($one.Line)" }
        Say "RESULT 2: winget ended with 0x$($list.Code.ToString('X8')), and $($updates.Count) programs have an update."
        if ($updates.Count -eq 0) { $list.Output | Select-Object -Last 10 | ForEach-Object { Say "  | $_" } }

        Say ''
        Say '3. Updating one program'
        $target = @($updates | Where-Object { -not $Id -or $_.Id -eq $Id })[0]
        if (-not $target) { Say "RESULT 3: not tried, because there is no update for $(if ($Id) { $Id } else { 'anything' }). Install an old version first, as written at the top of this script." }
        elseif ($target.Id -notmatch $idForm -or $target.To -notmatch $versionForm) { Say 'RESULT 3: not tried, because that is not an id and a version.' }
        else {
            Say "$($target.Id) to $($target.To)"
            $before = Get-Programs $user.Sid
            $started = [DateTime]::Now
            $update = Invoke-AsUser $user.Sid "-Id $($target.Id) -Version `"$($target.To)`"" 'update.json' 600
            $took = [int]([DateTime]::Now - $started).TotalSeconds
            $now = Get-Programs $user.Sid
            $changes = @(@($before.Keys) + @($now.Keys) | Sort-Object -Unique | Where-Object { $before[$_] -ne $now[$_] } | ForEach-Object { "$($before[$_]) -> $($now[$_])" })
            $update.Output | Where-Object { $_.Trim().Length -gt 3 -and $_ -notmatch '[\u2580-\u259F]' } | Select-Object -Last 12 | ForEach-Object { Say "  | $($_.Trim())" }
            if ($update.Problem) { Say "  | $($update.Problem)" }
            Say "RESULT 3: winget ended with $(if ($null -ne $update.Code) { "0x$($update.Code.ToString('X8'))" } else { 'nothing' }) after $took seconds. Changed in the list of the user: $(if ($changes) { $changes -join '; ' } else { 'nothing' })"
            # Packaged apps are not in that list, so winget is asked once more.
            $again = Invoke-AsUser $user.Sid '' 'list.json' 180
            $isLeft = @($again.Output | Where-Object { $_ -match "\s$([regex]::Escape($target.Id))\s" }).Count -gt 0
            Say "winget $(if ($again.Code -ne 0) { 'could not be asked again' } elseif ($isLeft) { 'STILL offers this update' } else { 'does not offer this update any more' })."
            Say 'Please add yourself: was a window or a question on the screen, and was the program open?'
        }
    }
    catch { Say "FAILED: $($_.Exception.Message)" }
    Say 'END'
    return
}

# ---- As administrator, by hand.
if (-not $ThrowawayMachine) { throw 'This updates a program. Run it only on a machine that is thrown away afterwards, with -ThrowawayMachine.' }
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this as administrator.' }
if ($Id -and $Id -notmatch $idForm) { throw 'That is not an id of winget.' }
if ($Account -and $Account -notmatch '^[^"\\/\[\]:;|=,+*?<>\x00-\x1f]+\\[^"\\/\[\]:;|=,+*?<>\x00-\x1f]+\z') { throw 'Write the account as PC\user.' }

$Folder = Join-Path $env:ProgramData "nexus-user-trial-$([Guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory $Folder, "$Folder\user"
# SYSTEM runs what is in here, so users may only read it. The folder for answers gets its rights later.
$null = & "$env:SystemRoot\System32\icacls.exe" $Folder /inheritance:r /grant '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX'
if ($LASTEXITCODE -ne 0) { throw 'The folder could not be protected.' }
Copy-Item -LiteralPath $PSCommandPath "$Folder\trial.ps1"
$log = "$Folder\log.txt"
$arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$Folder\trial.ps1`" -Phase System -Folder `"$Folder`""
if ($Id) { $arguments += " -Id $Id" }
if ($Account) { $arguments += " -Account `"$Account`"" }
$task = "Nexus user trial $([Guid]::NewGuid().ToString('N'))"
$null = Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute $powershell -Argument $arguments) -Principal (New-ScheduledTaskPrincipal -UserId SYSTEM -RunLevel Highest) `
    -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 20) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries)
try {
    Start-ScheduledTask $task
    $shown = 0
    do {
        Start-Sleep 2
        $isDone = (Get-ScheduledTask $task).State -ne 'Running'
        $lines = @(Get-Content -LiteralPath $log -Encoding UTF8 -ErrorAction Ignore)
        if ($lines.Count -gt $shown) { $lines[$shown..($lines.Count - 1)]; $shown = $lines.Count }
    } until ($isDone)
    if ($lines -notcontains 'END') { Write-Warning "It stopped halfway, with code $((Get-ScheduledTaskInfo $task).LastTaskResult)." }
}
finally {
    Unregister-ScheduledTask $task -Confirm:$false
}
Write-Host "Kept in $log"
