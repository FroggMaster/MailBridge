[CmdletBinding()]
param(
    [string]$DataDir
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dashboardFileName = if ($IsWindows) { 'mailbridge-dashboard.exe' } else { 'mailbridge-dashboard' }
$dashboardPath = Join-Path $root ("src{0}MailBridge.Dashboard{0}bin{0}Release{0}net10.0{0}{1}" -f [IO.Path]::DirectorySeparatorChar, $dashboardFileName)
$dashboardUrl = 'http://127.0.0.1:18080'
$dashboardProcess = $null

try {
    $dashboardProcess = Get-CimInstance Win32_Process -Filter "Name = 'mailbridge-dashboard.exe'" |
        Where-Object { $_.ExecutablePath -eq $dashboardPath } |
        Select-Object -First 1
}
catch {
    # The dashboard may be running on another platform or its process path may
    # not be available. The API stop request is still attempted below.
}

if (-not $dashboardProcess) {
    $dashboardProcess = Get-Process -Name 'mailbridge-dashboard' -ErrorAction SilentlyContinue |
        Select-Object -First 1
}

$serviceStopped = $false
try {
    $result = Invoke-RestMethod -Uri "$dashboardUrl/api/service/stop" -Method Post -TimeoutSec 10
    $serviceStopped = [bool]$result.succeeded
}
catch {
    # The dashboard may already be stopped. Fall back to the service process
    # control endpoint when it is running independently.
    try {
        Invoke-RestMethod -Uri 'http://127.0.0.1:18081/control/stop' -Method Post -TimeoutSec 10 | Out-Null
        $serviceStopped = $true
    }
    catch {
    }
}

if ($dashboardProcess) {
    Stop-Process -Id $dashboardProcess.ProcessId -Force
}

if ($serviceStopped) {
    Write-Output 'MailBridge stopped.'
}
else {
    Write-Output 'MailBridge was not running.'
}
