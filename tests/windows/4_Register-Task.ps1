<#
.SYNOPSIS
  Registers a Windows scheduled task that runs 3_RunCycle.ps1 every 15 minutes (the Clientele cadence) for
  -Hours hours, then stops. It runs as the current account, which must be the one that ran 0_Setup.ps1,
  because the DPAPI-protected tokens can only be decrypted by that account.
  "Run whether user is logged on or not" needs the account password (Windows stores it; this script does not).
.EXAMPLE
  .\4_Register-Task.ps1 -Hours 48
.EXAMPLE
  .\4_Register-Task.ps1 -Unregister
#>
param([int]$Hours = 48, [int]$IntervalMinutes = 15, [switch]$Unregister, [string]$TaskName = 'ClienteleKit - Dynatrace DQL cycle')
Import-Module (Join-Path $PSScriptRoot 'ClienteleKit.psm1') -Force
if ($Unregister) { Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false; Write-KitLog "Removed task '$TaskName'"; return }
if (-not (Test-KitWindowsPowerShell)) { throw 'Run this in Windows PowerShell 5.1.' }
[void](Get-KitConfig)   # refuses a production URL

$script = Join-Path $PSScriptRoot '3_RunCycle.ps1'
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$script`"" -WorkingDirectory $PSScriptRoot
$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes $IntervalMinutes) -RepetitionDuration (New-TimeSpan -Hours $Hours)
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 10) -StartWhenAvailable
$cred = Get-Credential -UserName "$env:USERDOMAIN\$env:USERNAME" -Message 'Password for this account (lets the task run while logged off)'
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings `
    -User $cred.UserName -Password $cred.GetNetworkCredential().Password -RunLevel Limited -Force | Out-Null
Write-KitLog "Registered '$TaskName': every $IntervalMinutes min for $Hours h from $((Get-Date).AddMinutes(1).ToString('u')). Logs: state\logs\. Report: 5_Analyze.ps1"
