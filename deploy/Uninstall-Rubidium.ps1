#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Stops and removes the Rubidium Windows service. Program files and logs are left in place.
#>
[CmdletBinding(SupportsShouldProcess)]
param()

$ErrorActionPreference = 'Stop'
$serviceName = 'Rubidium'

$service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if (-not $service) {
    Write-Host "The '$serviceName' service is not installed."
    return
}

if ($service.Status -ne 'Stopped' -and $PSCmdlet.ShouldProcess($serviceName, 'Stop service')) {
    Stop-Service -Name $serviceName
    $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
}

if ($PSCmdlet.ShouldProcess($serviceName, 'Delete service')) {
    # Remove-Service needs PowerShell 6+; sc.exe works in Windows PowerShell 5.1 too.
    $output = & sc.exe delete $serviceName
    if ($LASTEXITCODE -ne 0) { throw "sc.exe delete failed: $output" }
    Write-Host "Removed '$serviceName'. Program files and logs were not deleted."
}
