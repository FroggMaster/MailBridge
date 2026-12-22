[CmdletBinding()]
param(
    [string]$DataDir
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dashboardFileName = if ($IsWindows) { 'mailbridge-dashboard.exe' } else { 'mailbridge-dashboard' }
$dashboardPath = Join-Path $root ("src{0}MailBridge.Dashboard{0}bin{0}Release{0}net10.0{0}{1}" -f [IO.Path]::DirectorySeparatorChar, $dashboardFileName)
$dashboardUrl = 'http://127.0.0.1:18080'
$statusUrl = "$dashboardUrl/api/v1/status"

if (-not (Test-Path -LiteralPath $dashboardPath)) {
    throw "Dashboard executable not found. Build the solution first: $dashboardPath"
}

try {
    $status = Invoke-RestMethod -Uri $statusUrl -Method Get -TimeoutSec 3
    if ($null -ne $status) {
        $service = $status.service
        if ($service.running) {
            Write-Output "MailBridge is already running (service pid $($service.processId))."
        }
        else {
            Invoke-RestMethod -Uri "$dashboardUrl/api/service/start" -Method Post -TimeoutSec 10 | Out-Null
            Write-Output 'MailBridge synchronization service started.'
        }

        exit 0
    }
}
catch {
    # The dashboard is not running yet. Start it below.
}

$arguments = @()
if (-not [string]::IsNullOrWhiteSpace($DataDir)) {
    $arguments += '--data-dir'
    $arguments += $DataDir
}

Start-Process -FilePath $dashboardPath -ArgumentList $arguments -WorkingDirectory $root | Out-Null

for ($attempt = 0; $attempt -lt 30; $attempt++) {
    Start-Sleep -Seconds 1
    try {
        $status = Invoke-RestMethod -Uri $statusUrl -Method Get -TimeoutSec 3
        if ($null -ne $status) {
            Write-Output "MailBridge started (dashboard $dashboardUrl)."
            exit 0
        }
    }
    catch {
        # Keep waiting while the dashboard starts.
    }
}

throw "MailBridge dashboard did not become ready at $dashboardUrl."
