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

# Waits for one request, answers it, and gives back what was in it.
function Receive-Request($path, $credential, $answer) {
    $waiting = $nexus.GetContextAsync()
    if (-not $waiting.Wait(90000)) { throw "Nothing came in for $path" }
    $context = $waiting.Result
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

$update = Start-Agent install
$null = $update.Handle
$null = Receive-Request /api/agents/report made-up-credential $settings
Wait-Agent $update
Assert ((Get-Service $service).Status -eq 'Running') 'it runs again after an update'

# Its scheduled task updates it. GitHub doesn't have this version, so it comes through Nexus.
function Send-File($name) {
    $waiting = $nexus.GetContextAsync()
    if (-not $waiting.Wait(90000)) { throw "Nobody asked for $name" }
    $context = $waiting.Result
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
for ($i = 0; $i -lt 20 -and (Get-Service $service -ErrorAction Ignore); $i++) { Start-Sleep 1 }
Assert (-not (Get-Service $service -ErrorAction Ignore)) 'the service is gone'
Assert (-not (Get-ScheduledTask $task -ErrorAction Ignore)) 'the scheduled task is gone'
$nexus.Stop()
