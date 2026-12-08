#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs Rubidium as a Windows service from a published folder.

.DESCRIPTION
    Creates the "Rubidium" service (automatic start, restarts after a crash), runs it under the given account,
    creates the log folder from appsettings.json and gives the account write access to it.
    Run it from the publish folder, or pass -Path. Edit appsettings.json (enable at least one schedule) first.

.PARAMETER Path
    Folder that contains Rubidium.exe and appsettings.json. Defaults to this script's folder.

.PARAMETER Account
    Account the service runs as. The default virtual account "NT SERVICE\Rubidium" needs no password and has
    only the rights it is given. Use "LocalSystem" to run with full local rights.

.PARAMETER Start
    Start the service after installing it.

.EXAMPLE
    .\Install-Rubidium.ps1 -Start
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$Path = $PSScriptRoot,
    [string]$Account = 'NT SERVICE\Rubidium',
    [switch]$Start
)

$ErrorActionPreference = 'Stop'
$serviceName = 'Rubidium'

$Path = (Resolve-Path -LiteralPath $Path).ProviderPath
$exe = Join-Path $Path 'Rubidium.exe'
if (-not (Test-Path -LiteralPath $exe)) {
    throw "Rubidium.exe was not found in '$Path'. Run this script from the publish folder or pass -Path."
}
if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
    throw "The '$serviceName' service already exists. To update it, stop it and replace the files; to reinstall, run Uninstall-Rubidium.ps1 first."
}

function Invoke-Sc {
    param([string[]]$Arguments)
    $output = & sc.exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "sc.exe $($Arguments -join ' ') failed: $output" }
}

if ($PSCmdlet.ShouldProcess($serviceName, "Create service for $exe")) {
    New-Service -Name $serviceName -BinaryPathName "`"$exe`"" -DisplayName 'Rubidium task scheduler' `
        -Description 'Calls configured URLs with HTTP GET on cron schedules.' -StartupType Automatic | Out-Null

    if ($Account -ne 'LocalSystem') {
        Invoke-Sc @('config', $serviceName, 'obj=', $Account)
    }

    # Restart 1 minute after a crash (twice), then give up; the failure count resets after a day.
    Invoke-Sc @('failure', $serviceName, 'reset=', '86400', 'actions=', 'restart/60000/restart/60000//0')
}

# Same rules as the service: relative to the exe folder, environment variables expanded, default "logs".
$settings = Get-Content -LiteralPath (Join-Path $Path 'appsettings.json') -Raw | ConvertFrom-Json
$logDirectory = $settings.Rubidium.Logging.Directory
if ([string]::IsNullOrWhiteSpace($logDirectory)) { $logDirectory = 'logs' }
$logDirectory = [Environment]::ExpandEnvironmentVariables($logDirectory.Trim())
if (-not [IO.Path]::IsPathRooted($logDirectory)) { $logDirectory = Join-Path $Path $logDirectory }

if ($PSCmdlet.ShouldProcess($logDirectory, "Create log folder and grant $Account write access")) {
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
    if ($Account -ne 'LocalSystem') {
        $output = & icacls.exe $logDirectory /grant "${Account}:(OI)(CI)M"
        if ($LASTEXITCODE -ne 0) { throw "icacls failed: $output" }
    }
}

Write-Host "Installed '$serviceName' running as $Account. Logs: $logDirectory"

if ($Start -and $PSCmdlet.ShouldProcess($serviceName, 'Start service')) {
    Start-Service -Name $serviceName
    Write-Host "Started. If it stops again, check the newest file in $logDirectory."
}
