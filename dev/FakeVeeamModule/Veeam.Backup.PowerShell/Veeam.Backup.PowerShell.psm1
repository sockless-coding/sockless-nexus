# A stand-in for the PowerShell module of Veeam, with made-up answers. It only has what the agent uses. For the tests and the CI.
$web, $mail, $copied = '11111111-0000-0000-0000-000000000001', '11111111-0000-0000-0000-000000000002', '11111111-0000-0000-0000-000000000003'
$nightly, $laptops, $copy, $off = '22222222-0000-0000-0000-000000000001', '22222222-0000-0000-0000-000000000002', '22222222-0000-0000-0000-000000000003', '22222222-0000-0000-0000-000000000004'
$day = [DateTime]::new(2026, 12, 30, 21, 0, 0, [DateTimeKind]::Utc).ToLocalTime()
$connected = $false

function Test-Connection { if (-not $script:connected) { throw 'Not connected.' } }
function Connect-VBRServer($Server) {
    if ($env:FAKE_VEEAM_REFUSES) { throw 'Access is denied. The user is no Backup Administrator.' }
    $script:connected = $true
}
function Disconnect-VBRServer { $script:connected = $false }
function Get-VBRBackupServerInfo { Test-Connection; [pscustomobject]@{ Name = 'localhost'; Build = [version]'13.0.0.1'; PatchLevel = '' } }

function New-Repository($id, $name, $total, $free, $unavailable = $false) {
    $store = [pscustomobject]@{ Id = [guid]$id; Name = $name; Description = 'Made up'; IsUnavailable = $unavailable }
    $space = [pscustomobject]@{ CachedTotalSpace = [pscustomobject]@{ InBytes = [long]$total }; CachedFreeSpace = [pscustomobject]@{ InBytes = [long]$free } }
    $store | Add-Member ScriptMethod GetContainer { $space }.GetNewClosure() -PassThru
}
function Get-VBRBackupRepository([switch] $ScaleOut) {
    Test-Connection
    if ($ScaleOut) { return [pscustomobject]@{ Name = 'Large'; Extent = @([pscustomobject]@{ Repository = New-Repository '33333333-0000-0000-0000-000000000003' 'Part of large' 1000 50 $true }) } }
    New-Repository '33333333-0000-0000-0000-000000000001' 'Main repository' 1000 600
    New-Repository '33333333-0000-0000-0000-000000000002' 'Without a limit' -1 -1
}

function New-Session($job, $at, $result, $state = 'Stopped') { [pscustomobject]@{ JobId = [guid]$job; CreationTime = $at; EndTime = $at; Result = $result; State = $state } }
function Get-VBRBackupSession {
    Test-Connection
    New-Session $nightly $day 'None' 'Working'
    New-Session $nightly $day.AddDays(-1) 'Warning'
    New-Session $nightly $day.AddDays(-2) 'Success'
}
function Get-VBRComputerBackupJobSession { Test-Connection; New-Session $laptops $day 'Failed' }
function Get-VBRJob {
    Test-Connection
    Write-Warning 'This cmdlet is no longer supported for computer backup jobs.'
    [pscustomobject]@{ Id = [guid]$nightly; Name = 'Nightly'; TypeToString = 'VMware Backup'; IsScheduleEnabled = $true }
    [pscustomobject]@{ Id = [guid]$laptops; Name = 'Laptops'; TypeToString = 'Windows Agent Backup'; IsScheduleEnabled = $true }
    [pscustomobject]@{ Id = [guid]$off; Name = 'No longer used'; TypeToString = 'VMware Backup'; IsScheduleEnabled = $false }
}
function Get-VBRComputerBackupJob { Test-Connection; [pscustomobject]@{ Id = [guid]$laptops; Name = 'Laptops'; Type = 'Workstation'; JobEnabled = $true } }
function Get-VBRBackupCopyJob { Test-Connection; [pscustomobject]@{ Id = [guid]$copy; Name = 'Elsewhere'; Type = 'BackupSync'; JobEnabled = $true; LastResult = 'Success'; LastState = 'Idle' } }

function New-Point($of, $name, $at, $kind = 'Backup', $damaged = $false) {
    $backup = [pscustomobject]@{ JobType = $kind; TypeToString = "VMware $kind" }
    $point = [pscustomobject]@{ ObjectId = [guid]$of; BackupId = "$kind"; Name = $name; CreationTime = $at; IsCorrupted = $damaged }
    $point | Add-Member ScriptMethod GetBackup { $backup }.GetNewClosure() -PassThru
}
function Get-VBRRestorePoint {
    Test-Connection
    New-Point $web "web, renamed $([char]0xE9)" $day
    New-Point $web 'web' $day.AddDays(-1) 'Backup' $true
    New-Point $web "web, renamed $([char]0xE9)" $day.AddDays(1) 'Replica'
    New-Point $mail 'mail' $day.AddDays(-1) 'Backup' $true
    New-Point $copied 'only a replica' $day 'Replica'
}
Export-ModuleMember -Function *-VBR*
