# Installs the agent as a real Windows service, against a stand-in for Nexus, then updates and removes it.
# Only for a machine that is thrown away afterwards, such as the one of the CI: .\dev\try-windows-agent.ps1 <agent> <folder with a signed version 9999.1.1>
param([Parameter(Mandatory)][string] $Agent, [Parameter(Mandatory)][string] $Release)
$ErrorActionPreference = 'Stop'
if ($env:CI -ne 'true') { throw 'This installs a service, so it only runs in the CI.' }

$service = 'SocklessNexusAgent'
$data = "$env:ProgramFiles\Sockless Nexus Agent\data"
$nexus = [Net.HttpListener]::new()
$nexus.Prefixes.Add('http://localhost:8099/')
$nexus.Start()

function Assert($condition, $what) { if (-not $condition) { throw "Not true: $what" }; Write-Host "ok  $what" }

# Waits for the next request. The worker asks for work whenever Windows starts it, so its requests are answered in between.
function Wait-Request($path, $seconds = 90) {
    $end = [DateTime]::Now.AddSeconds($seconds)
    while ($true) {
        $waiting = $nexus.GetContextAsync()
        if (-not $waiting.Wait([Math]::Max(1, [int]($end - [DateTime]::Now).TotalMilliseconds))) { throw "Nothing came in for $path" }
        $context = $waiting.Result
        if ($path -eq '/api/agents/work' -or $context.Request.Url.AbsolutePath -ne '/api/agents/work') { return $context }
        $bytes = [Text.Encoding]::UTF8.GetBytes($noWork)
        $context.Response.ContentType = 'application/json'
        $context.Response.OutputStream.Write($bytes, 0, $bytes.Length)
        $context.Response.Close()
    }
}

# Waits for one request, answers it, and gives back what was in it.
function Receive-Request($path, $credential, $answer, $seconds = 90) {
    $context = Wait-Request $path $seconds
    Assert ($context.Request.Url.AbsolutePath -eq $path) "a request for $path"
    if ($credential) { Assert ($context.Request.Headers['Authorization'] -eq "Bearer $credential") 'it carries the credential' }
    $body = [IO.StreamReader]::new($context.Request.InputStream).ReadToEnd() | ConvertFrom-Json
    $bytes = [Text.Encoding]::UTF8.GetBytes($answer)
    $context.Response.ContentType = 'application/json'
    $context.Response.OutputStream.Write($bytes, 0, $bytes.Length)
    $context.Response.Close()
    $body
}

function Start-Agent([string[]] $arguments) { Start-Process $Agent $arguments -NoNewWindow -PassThru }
function Wait-Agent($process) { if (-not $process.WaitForExit(60000)) { throw 'The installer did not end' }; Assert ($process.ExitCode -eq 0) 'the installer ended well' }

$settings = '{"intervalMinutes":60,"scanNetworks":[]}'
$noWork = '{"order":null,"waitSeconds":null}'

$install = Start-Agent install, --server, http://localhost:8099, --token, one-time
$null = $install.Handle # or the exit code gets lost
$enrol = Receive-Request /api/agents/enrol $null '{"credential":"made-up-credential"}'
Assert ($enrol.token -eq 'one-time') 'it enrols with the token'
$report = Receive-Request /api/agents/report made-up-credential $settings
Wait-Agent $install
Assert ($report.host.name -eq $env:COMPUTERNAME) 'the service reports this machine'
Write-Host "    problems: $($report.problems -join '; ')"
$running = Get-CimInstance Win32_Service -Filter "Name='$service'"
Assert ($running.State -eq 'Running') 'the service runs'
Assert ($running.StartName -eq "NT SERVICE\$service") 'under an account of its own'
$readers = (Get-Acl "$data\agent.json").Access.IdentityReference.Value | Sort-Object -Unique
Assert (($readers -join ', ') -eq "BUILTIN\Administrators, NT AUTHORITY\SYSTEM, NT SERVICE\$service") 'nobody else can read the credential'

# A program that only this user has, for the worker to find.
$null = New-Item -Force 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\NexusTrial' | New-ItemProperty -Name DisplayName -Value 'Made-up program'

# The worker, which changes software when Nexus asks. The first time it looks for updates of Windows, which takes a while.
$workTask = 'Sockless Nexus agent work'
Assert ((Get-ScheduledTask $workTask).Principal.UserId -eq 'SYSTEM') 'the worker runs as SYSTEM'
Start-ScheduledTask $workTask
$work = Receive-Request /api/agents/work made-up-credential $noWork 600
Assert ($work.version -eq '2026.1.1') 'the worker asks for work'

# Reading Veeam, from a stand-in for its module. Windows asks for the password of the account by hand, so the task itself is not made here.
$installed = "$env:ProgramFiles\Sockless Nexus Agent\sockless-nexus-agent.exe"
& $installed veeam --account 'nobody-with-this-name'
Assert ($LASTEXITCODE -eq 1) 'an account that is not there is refused'
Copy-Item -Recurse "$PSScriptRoot\FakeVeeamModule\*" "$env:ProgramFiles\WindowsPowerShell\Modules"
$null = New-Item -ItemType Directory "$data\veeam"
& $installed read-veeam
Assert ($LASTEXITCODE -eq 0) 'it reads Veeam'

$update = Start-Agent install
$null = $update.Handle
$report = Receive-Request /api/agents/report made-up-credential $settings
Wait-Agent $update
Assert ($report.backups.jobs.Count -eq 4 -and $report.backups.readAt) 'the service reports what was read from Veeam'
Assert ((Get-Service $service).Status -eq 'Running') 'it runs again after an update'
Assert (-not ($report.problems -match 'Microsoft Store could not be read')) 'the worker could read the apps from the Store'
$found = Get-Content -Raw "$data\updates.json" | ConvertFrom-Json
Assert ($null -ne $found.StoreApps -and -not $found.StoreProblem) 'it wrote down which there are'
Assert ($null -ne $found.Troubles -and -not $found.TroubleProblem) 'it looked for what may keep apps from being updated'
Assert (@($found.Troubles.Problems).Count -eq 0) "it could read all of that$(if ($found.Troubles.Problems) { ": $($found.Troubles.Problems -join '; ')" })"
Write-Host "    apps with a known user: $(@($found.Troubles.Apps | Where-Object { $_.Users.Count -gt 0 }).Count) of $(@($found.Troubles.Apps).Count), failures in the log: $(@($found.Troubles.Failures).Count)"
$own = @($found.Users | Where-Object { $_.Account -eq [Security.Principal.WindowsIdentity]::GetCurrent().Name })
Assert ($own.Count -eq 1 -and $own[0].Programs.Name -contains 'Made-up program') 'it found the program of one user, with the account'
Write-Host "    winget in the session of this user: $(if ($own[0].Problem) { $own[0].Problem } else { 'asked' })"
Write-Host "    apps from the Store: $(@($found.StoreApps).Count), such as $(@($found.StoreApps | Select-Object -First 3).Name -join ', ')"

# Its scheduled task updates it. GitHub doesn't have this version, so it comes through Nexus.
function Send-File($name) {
    $context = Wait-Request "/api/agents/update/$name"
    Assert ($context.Request.Url.AbsolutePath -eq "/api/agents/update/$name") "a request for $name"
    $bytes = [IO.File]::ReadAllBytes((Join-Path (Resolve-Path $Release) $name))
    $context.Response.ContentLength64 = $bytes.Length
    $context.Response.OutputStream.Write($bytes, 0, $bytes.Length)
    $context.Response.Close()
}
$task = 'Sockless Nexus agent update'
Assert ((Get-ScheduledTask $task).Principal.UserId -eq 'SYSTEM') 'the update runs as SYSTEM'
Start-ScheduledTask $task
$ask = Receive-Request /api/agents/update made-up-credential '{"version":"9999.1.1"}'
Assert ($ask.version -eq '2026.1.1') 'it says which version it is'
Send-File sockless-nexus-agent.sha256
Send-File sockless-nexus-agent.sha256.sig
Send-File sockless-nexus-agent-win-x64.exe
$report = Receive-Request /api/agents/report made-up-credential $settings
Assert ($report.version -eq '9999.1.1') 'the new version reports'
for ($i = 0; $i -lt 60 -and (Get-ScheduledTask $task).State -eq 'Running'; $i++) { Start-Sleep 1 }
Assert ((Get-ScheduledTaskInfo $task).LastTaskResult -eq 0) 'the update ended well'
Assert ((& "$env:ProgramFiles\Sockless Nexus Agent\sockless-nexus-agent.exe" version) -eq '9999.1.1') 'the new version stays'

$remove = Start-Agent uninstall
$null = $remove.Handle
Wait-Agent $remove
Assert (-not (Test-Path "$data\agent.json")) 'the credential is gone'
Assert (-not (Test-Path "$data\veeam")) 'what was read from Veeam is gone'
for ($i = 0; $i -lt 20 -and (Get-Service $service -ErrorAction Ignore); $i++) { Start-Sleep 1 }
Assert (-not (Get-Service $service -ErrorAction Ignore)) 'the service is gone'
Assert (-not (Get-ScheduledTask $task, $workTask -ErrorAction Ignore)) 'the scheduled tasks are gone'
$nexus.Stop()
