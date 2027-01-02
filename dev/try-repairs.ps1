# Finds out whether SYSTEM can repair the apps of one user, before the agent gets such actions. It answers:
#   1. Can an app from the Store be registered again in the session of a user, and does it keep its data?
#   2. Can winget remove a program that only this user has, without questions?
#   3. Can SYSTEM remove an app from the Store for this user alone, do others keep it, and does it stay away?
#   4. Can registering bring it back after that?
# It REMOVES APPS AND THEIR DATA. Only for a Windows machine that is thrown away afterwards, such as a VM with a snapshot.
#
# First make two accounts, one of them without administrator rights, and install the same app from the Store for both. Start it once as each.
# As the one without those rights, also install a program for that user alone. It doesn't have to be the same app, such as:
#   winget install --id Microsoft.VisualStudioCode --exact --source winget --scope user
# The installer of Spotify ended with code 29 where the app from the Store was there already.
# Stay signed in as that user, and run this as administrator (Get-AppxPackage shows the PackageFamilyName of an app):
#   .\dev\try-repairs.ps1 -ThrowawayMachine [-App <package family name>] [-Id <id in winget>] [-Account <PC\user>]
# Watch the screen of that user meanwhile: does a window or a question appear? Then go back to the snapshot, and do it again while both are open.
param([switch] $ThrowawayMachine, [string] $App = '', [string] $Id = '', [string] $Account = '', [ValidateSet('', 'System', 'User')] [string] $Phase = '', [string] $Folder = '',
    [ValidateSet('State', 'Mark', 'Register', 'RemoveApp', 'RemoveProgram')] [string] $Do = 'State')
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$idForm = '^[A-Za-z0-9][A-Za-z0-9._+\-]{0,127}\z'
$appForm = '^[A-Za-z0-9.\-]{3,50}_[a-z0-9]{13}\z'
$powershell = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"

function Get-Reason($problem) {
    $exception = $problem.Exception
    while ($exception.InnerException) { $exception = $exception.InnerException }
    "$($exception.Message -replace '\s+', ' ') (0x$($exception.HResult.ToString('X8')))"
}

# ---- As the user, without the rights of an administrator. Every answer also says how the app is afterwards.
if ($Phase -eq 'User') {
    [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $answer = [ordered]@{
        Account = $identity.Name; IsElevated = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        Version = $null; Status = $null; HasMark = $false; IsOpen = $false; Code = $null; Output = @(); Problem = $null
    }
    # Stands for what an app keeps, such as the worlds of a game.
    $data = Join-Path $env:LOCALAPPDATA "Packages\$App"
    $mark = Join-Path $data 'LocalState\nexus-trial.txt'
    try {
        if ($Do -eq 'Mark') {
            if (-not (Test-Path -LiteralPath $data)) { throw 'this user has no data of the app. Start it once first.' }
            $null = New-Item -ItemType Directory -Force (Split-Path $mark)
            Set-Content -LiteralPath $mark 'kept'
        }
        elseif ($Do -eq 'Register') { Add-AppxPackage -RegisterByFamilyName -MainPackage $App }
        elseif ($Do -eq 'RemoveApp') { Get-AppxPackage | Where-Object { $_.PackageFamilyName -eq $App } | Remove-AppxPackage }
        elseif ($Do -eq 'RemoveProgram') {
            $answer.Output = @(& winget.exe uninstall --id $Id --exact --source winget --scope user --silent --accept-source-agreements --disable-interactivity | ForEach-Object { "$_" })
            $answer.Code = $LASTEXITCODE
        }
    }
    catch { $answer.Problem = Get-Reason $_ }
    try {
        if ($App) {
            $package = @(Get-AppxPackage | Where-Object { $_.PackageFamilyName -eq $App })[0]
            if ($package) {
                $answer.Version = "$($package.Version)"; $answer.Status = "$($package.Status)"
                $answer.IsOpen = @(Get-Process | Where-Object { $_.Path -and $_.Path.StartsWith("$($package.InstallLocation)\", 'OrdinalIgnoreCase') }).Count -gt 0
            }
            $answer.HasMark = Test-Path -LiteralPath $mark
        }
    }
    catch { if (-not $answer.Problem) { $answer.Problem = Get-Reason $_ } }
    # Under another name first, so that nobody reads half of it.
    $file = Join-Path $Folder "$Do.json"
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

    # The SIDs of who has the app.
    function Get-Owners {
        @(Get-AppxPackage -AllUsers | Where-Object { $_.PackageFamilyName -eq $App } | ForEach-Object { $_.PackageUserInformation } | Where-Object { "$($_.InstallState)" -like 'Installed*' } | ForEach-Object { "$($_.UserSecurityId.Sid)" } | Sort-Object -Unique)
    }

    # Starts the part above in the session of the user, and waits for its answer. What comes back is written by that user, so it is only shown and compared.
    function Invoke-AsUser($what, $seconds = 180) {
        $task = "Nexus repair trial $([Guid]::NewGuid().ToString('N'))"
        $out = Join-Path $Folder 'user'
        Remove-Item -LiteralPath "$out\$what.json" -ErrorAction Ignore
        $arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$Folder\trial.ps1`" -Phase User -Folder `"$out`" -Do $what"
        if ($App) { $arguments += " -App $App" }
        if ($Id) { $arguments += " -Id $Id" }
        $null = Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute $powershell -Argument $arguments) -Principal (New-ScheduledTaskPrincipal -UserId $user.Sid -LogonType Interactive -RunLevel Limited) `
            -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 15) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries)
        try {
            Start-ScheduledTask $task
            $end = [DateTime]::Now.AddSeconds($seconds)
            while (-not (Test-Path -LiteralPath "$out\$what.json")) {
                if ([DateTime]::Now -gt $end) { throw "no answer within $seconds seconds. The task is $((Get-ScheduledTask $task).State), with code 0x$((Get-ScheduledTaskInfo $task).LastTaskResult.ToString('X8')). Is a question on the screen?" }
                Start-Sleep 1
            }
            Get-Content -Raw -Encoding UTF8 -LiteralPath "$out\$what.json" | ConvertFrom-Json
        }
        finally {
            Stop-ScheduledTask $task -ErrorAction Ignore
            Unregister-ScheduledTask $task -Confirm:$false
        }
    }
    function Format-State($answer) { if ($answer.Version) { "version $($answer.Version), status $($answer.Status), $(if ($answer.IsOpen) { 'open' } else { 'closed' }), $(if ($answer.HasMark) { 'data kept' } else { 'DATA GONE' })" } else { "not installed for this user, $(if ($answer.HasMark) { 'data still there' } else { 'data gone' })" } }
    function Format-Problem($answer) { if ($answer.Problem) { "failed: $($answer.Problem)" } else { 'no problem reported' } }
    # One step that fails must not hide the answers of the others.
    function Step($number, $title, [scriptblock] $what) { Say ''; Say "$number. $title"; try { . $what } catch { Say "RESULT ${number}: failed: $(Get-Reason $_)" } }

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
        $state = Invoke-AsUser State
        if ($state.IsElevated) { throw 'what this user starts has the rights of an administrator. Use an account without them.' }
        if ($App -and -not $state.Version) { throw "$($user.Name) doesn't have $App." }

        if ($App) {
            Step 1 "Registering $App again for $($user.Name)" {
                $marked = Invoke-AsUser Mark
                if ($marked.Problem) { throw $marked.Problem }
                Say "Before: $(Format-State $marked)"
                $after = Invoke-AsUser Register 300
                Say "RESULT 1: $(Format-Problem $after). Now: $(Format-State $after)"
            }
        }
        if ($Id) {
            Step 2 "Removing $Id for $($user.Name)" {
                $before = Get-Programs $user.Sid
                $started = [DateTime]::Now
                $answer = Invoke-AsUser RemoveProgram 600
                $took = [int]([DateTime]::Now - $started).TotalSeconds
                Start-Sleep 10 # an uninstaller may go on by itself
                $now = Get-Programs $user.Sid
                $answer.Output | Where-Object { $_.Trim().Length -gt 3 -and $_ -notmatch '[\u2580-\u259F]' } | Select-Object -Last 12 | ForEach-Object { Say "  | $($_.Trim())" }
                $gone = @($before.Keys | Where-Object { -not $now.ContainsKey($_) } | ForEach-Object { $before[$_] })
                Say "RESULT 2: $(Format-Problem $answer), winget ended with $(if ($null -ne $answer.Code) { "0x$($answer.Code.ToString('X8'))" } else { 'nothing' }) after $took seconds. Gone from the list of the user: $(if ($gone) { $gone -join '; ' } else { 'NOTHING' })"
                if ($App) { Say "The app from the Store: $(Format-State (Invoke-AsUser State))" }
            }
        }
        if ($App) {
            Step 3 "Removing $App as SYSTEM, for $($user.Name) alone" {
                $before = Get-Owners
                $others = @($before | Where-Object { $_ -ne $user.Sid })
                Say "$($others.Count) others have it$(if ($others.Count -eq 0) { ', so this does not show whether they keep it' })."
                try {
                    Say "For new users of this machine: $(if (@(Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -eq $App.Split('_')[0] }).Count -gt 0) { 'installed by Windows' } else { 'not installed' })"
                }
                catch { Say "For new users of this machine: not known, $(Get-Reason $_)" }
                $how = 'as SYSTEM'
                try { Get-AppxPackage -User $user.Sid | Where-Object { $_.PackageFamilyName -eq $App } | Remove-AppxPackage -User $user.Sid }
                catch {
                    Say "As SYSTEM it failed: $(Get-Reason $_). Trying it as the user."
                    $how = 'as the user'
                    $answer = Invoke-AsUser RemoveApp 300
                    Say "As the user: $(Format-Problem $answer)"
                }
                $now = Get-Owners
                $lost = @($others | Where-Object { $now -notcontains $_ })
                Say "RESULT 3: $how, $(if ($now -contains $user.Sid) { 'it is STILL THERE' } else { 'it is gone for this user' }). Others who lost it too: $($lost.Count). $(Format-State (Invoke-AsUser State))"
                Start-Sleep 60
                Say "After a minute it $(if ((Get-Owners) -contains $user.Sid) { 'CAME BACK or is still there' } else { 'is still gone' })."
            }
            Step 4 'Registering it after it was removed' {
                if ((Get-Owners) -contains $user.Sid) { Say 'RESULT 4: not tried, because it is still there.' }
                else {
                    $answer = Invoke-AsUser Register 300
                    Say "RESULT 4: $(Format-Problem $answer). Now: $(Format-State $answer)"
                }
            }
        }
        Say ''
        Say 'Please add yourself: was a window or a question on the screen, were the app and the program open, and does the app start?'
    }
    catch { Say "FAILED: $(Get-Reason $_)" }
    Say 'END'
    return
}

# ---- As administrator, by hand.
if (-not $ThrowawayMachine) { throw 'This removes apps and their data. Run it only on a machine that is thrown away afterwards, with -ThrowawayMachine.' }
if ($PSVersionTable.PSEdition -eq 'Core') { throw 'Run this in Windows PowerShell (powershell.exe).' }
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this as administrator.' }
if (-not $App -and -not $Id) { throw 'Name an app from the Store with -App, a program in winget with -Id, or both.' }
if ($App -and $App -cnotmatch $appForm) { throw 'That is not a package family name.' }
if ($Id -and $Id -notmatch $idForm) { throw 'That is not an id of winget.' }
if ($Account -and $Account -notmatch '^[^"\\/\[\]:;|=,+*?<>\x00-\x1f]+\\[^"\\/\[\]:;|=,+*?<>\x00-\x1f]+\z') { throw 'Write the account as PC\user.' }

$Folder = Join-Path $env:ProgramData "nexus-repair-trial-$([Guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory $Folder, "$Folder\user"
# SYSTEM runs what is in here, so users may only read it. The folder for answers gets its rights later.
$null = & "$env:SystemRoot\System32\icacls.exe" $Folder /inheritance:r /grant '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX'
if ($LASTEXITCODE -ne 0) { throw 'The folder could not be protected.' }
Copy-Item -LiteralPath $PSCommandPath "$Folder\trial.ps1"
$log = "$Folder\log.txt"
$arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$Folder\trial.ps1`" -Phase System -Folder `"$Folder`""
if ($App) { $arguments += " -App $App" }
if ($Id) { $arguments += " -Id $Id" }
if ($Account) { $arguments += " -Account `"$Account`"" }
$task = "Nexus repair trial $([Guid]::NewGuid().ToString('N'))"
$null = Register-ScheduledTask $task -Action (New-ScheduledTaskAction -Execute $powershell -Argument $arguments) -Principal (New-ScheduledTaskPrincipal -UserId SYSTEM -RunLevel Highest) `
    -Settings (New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 40) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries)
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
