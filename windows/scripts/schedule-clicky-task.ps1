<#
.SYNOPSIS
    Schedules a recurring Clicky agent task with Windows Task Scheduler.

.DESCRIPTION
    The scheduled task runs `Clicky.App.exe --task "<text>"`. If Clicky is
    running, the task is handed to it (progress, Allow/Deny prompts and a tray
    notification as usual); if not, Clicky starts and runs it. Every result is
    saved under %APPDATA%\Clicky\agent\results (tray > Task results).

    Tasks run only while you are signed in to Windows (they may need your
    screen and your Allow/Deny answers). Scheduled tasks are named
    "Clicky - <Name>".

.EXAMPLE
    .\schedule-clicky-task.ps1 -Name "Morning brief" -Task "@daily-brief" -At 07:45 -Weekdays
.EXAMPLE
    .\schedule-clicky-task.ps1 -Name "Inbox" -Task "@inbox-triage" -At 13:00
.EXAMPLE
    .\schedule-clicky-task.ps1 -List
.EXAMPLE
    .\schedule-clicky-task.ps1 -Remove -Name "Inbox"
#>
[CmdletBinding(DefaultParameterSetName = 'Add')]
param(
    [Parameter(ParameterSetName = 'Add', Mandatory)]
    [Parameter(ParameterSetName = 'Remove', Mandatory)]
    [string]$Name,

    [Parameter(ParameterSetName = 'Add', Mandatory)]
    [string]$Task,

    [Parameter(ParameterSetName = 'Add', Mandatory)]
    [string]$At,

    [Parameter(ParameterSetName = 'Add')]
    [switch]$Weekdays,

    # Path to Clicky.App.exe; defaults to the repo's Release build.
    [Parameter(ParameterSetName = 'Add')]
    [string]$ClickyExe,

    [Parameter(ParameterSetName = 'List', Mandatory)]
    [switch]$List,

    [Parameter(ParameterSetName = 'Remove', Mandatory)]
    [switch]$Remove
)

$ErrorActionPreference = 'Stop'
$prefix = 'Clicky - '

switch ($PSCmdlet.ParameterSetName) {
    'List' {
        Get-ScheduledTask -TaskName "$prefix*" -ErrorAction SilentlyContinue |
            ForEach-Object {
                $info = $_ | Get-ScheduledTaskInfo
                [pscustomobject]@{
                    Name    = $_.TaskName.Substring($prefix.Length)
                    Task    = ($_.Actions | Select-Object -First 1).Arguments
                    NextRun = $info.NextRunTime
                    LastRun = $info.LastRunTime
                }
            }
        return
    }
    'Remove' {
        Unregister-ScheduledTask -TaskName "$prefix$Name" -Confirm:$false
        Write-Host "Removed '$prefix$Name'."
        return
    }
}

if (-not $ClickyExe) {
    $repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
    $ClickyExe = Get-ChildItem (Join-Path $repoRoot 'src\Clicky.App\bin\Release') -Recurse -Filter 'Clicky.App.exe' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $ClickyExe -or -not (Test-Path $ClickyExe)) {
    throw "Clicky.App.exe not found. Build it (dotnet build windows\Clicky.sln -c Release) or pass -ClickyExe."
}

$time = [datetime]::ParseExact($At, 'HH:mm', [Globalization.CultureInfo]::InvariantCulture)
$trigger = if ($Weekdays) {
    New-ScheduledTaskTrigger -Weekly -DaysOfWeek Monday, Tuesday, Wednesday, Thursday, Friday -At $time
} else {
    New-ScheduledTaskTrigger -Daily -At $time
}

# The task text is one argument; embedded quotes are escaped for the command line.
$escaped = $Task.Replace('"', '\"')
$action = New-ScheduledTaskAction -Execute $ClickyExe -Argument "--task `"$escaped`"" -WorkingDirectory (Split-Path $ClickyExe)
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Hours 1) -MultipleInstances IgnoreNew
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited

Register-ScheduledTask -TaskName "$prefix$Name" -Action $action -Trigger $trigger -Settings $settings -Principal $principal `
    -Description "Clicky agent task: $Task" -Force | Out-Null

$when = if ($Weekdays) { "weekdays at $At" } else { "daily at $At" }
Write-Host "Scheduled '$prefix$Name' ($when): $Task"
