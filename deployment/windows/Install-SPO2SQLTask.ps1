<#
.SYNOPSIS
    Registers the SPO2SQL scheduled task (Windows counterpart of
    deployment/spo2sql.timer on Linux).

.DESCRIPTION
    Creates a daily scheduled task that runs SPO2SQL.Console.exe from the
    publish folder with the current user principal, whether logged on or not.
    A failed run must page a human (exit codes 1-4; see docs/OPERATIONS.md) —
    the task is deliberately configured NOT to restart repeatedly on failure:
    multiple instances are ignored and the task stops after the execution
    time limit.

.PARAMETER PublishDir
    Folder containing SPO2SQL.Console.exe (the `dotnet publish` output).
    Must be writable only by the service account.

.PARAMETER At
    Daily trigger time (HH:mm). Default 02:00.

.PARAMETER TaskName
    Scheduled task name. Default 'SPO2SQL Sync'.

.EXAMPLE
    .\Install-SPO2SQLTask.ps1 -PublishDir C:\spo2sql -At 02:00
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir,

    [string]$At = '02:00',

    [string]$TaskName = 'SPO2SQL Sync'
)

$ErrorActionPreference = 'Stop'

$exe = Join-Path $PublishDir 'SPO2SQL.Console.exe'
if (-not (Test-Path $exe)) {
    throw "SPO2SQL.Console.exe not found under '$PublishDir'. Publish first: dotnet publish src/SPO2SQL.Console -c Release -r win-x64"
}

# Secrets: set SPO2SQL_* machine/user environment variables (see
# deployment/environment.example) or run `--setup-secrets` once as the task
# user to populate the DPAPI store. Never put secrets in this script.

$action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $PublishDir
$trigger = New-ScheduledTaskTrigger -Daily -At $At
$principal = New-ScheduledTaskPrincipal -UserId "$env:COMPUTERNAME\$env:USERNAME" `
    -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries:$false `
    -DontStopIfGoingOnBatteries:$false `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew `
    -ExecutionTimeLimit (New-TimeSpan -Hours 1) `
    -RestartCount 0

Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger `
    -Principal $principal -Settings $settings -Force | Out-Null

Write-Host "Registered scheduled task '$TaskName' (daily at $At, IgnoreNew, 1h limit, no restart-on-failure)."
Write-Host "Pre-flight first:  & '$exe' --validate-only"
