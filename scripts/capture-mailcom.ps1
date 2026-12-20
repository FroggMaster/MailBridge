<#
.SYNOPSIS
    Runs the provider probe against a mail.com account, so that the provider's real API can be
    observed and recorded.

.DESCRIPTION
    The probe opens a Chromium window on your desktop, fills in the account address, and waits for
    you to complete the login by hand. It never reads your password, never solves a challenge, and
    never sends a message unless you explicitly pass -AllowSend and then type SEND at a prompt.

    When the login completes the probe explores the application, opens a message, and records the
    provider's own API calls into a sanitized HAR and an endpoint inventory. The artifacts contain
    message content, so the output directory is treated as confidential and is never committed.

    Run this from your own terminal rather than waiting for an automated run, so that the window
    stays open for as long as you need it. There is no timeout.

.PARAMETER Address
    The account address to sign in with.

.PARAMETER ProfileDir
    Where the browser keeps its persistent profile. One directory per account, and it is a
    credential: it holds the provider's session state. Keep it outside the repository.

.PARAMETER OutDir
    Where the capture artifacts are written.

.PARAMETER Url
    The page to open. The default is the provider's public landing page, which is where the login
    form lives.

.PARAMETER AllowSend
    Enables the send step. Even then, the probe asks you to type SEND and then submits the message
    itself, so nothing is sent unless you confirm.

.EXAMPLE
    .\scripts\capture-mailcom.ps1 -Address someone@example.com
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $Address,

    [string] $ProfileDir = (Join-Path $env:LOCALAPPDATA 'MailBridge\probe-profile'),

    [string] $OutDir = (Join-Path $env:LOCALAPPDATA 'MailBridge\captures'),

    [string] $Url = 'https://www.mail.com/',

    [switch] $AllowSend
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$probe = Join-Path $repoRoot 'src\MailBridge.ProviderProbe\bin\Release\net10.0\probe.exe'
if (-not (Test-Path -LiteralPath $probe)) {
    $probe = Join-Path $repoRoot 'src\MailBridge.ProviderProbe\bin\Debug\net10.0\probe.exe'
}

if (-not (Test-Path -LiteralPath $probe)) {
    throw "The probe was not built. Run: dotnet build -c Release $repoRoot"
}

New-Item -ItemType Directory -Force -Path $ProfileDir, $OutDir | Out-Null

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$out = Join-Path $OutDir "mailcom-$stamp"

Write-Host ''
Write-Host 'A Chromium window will open on your desktop.' -ForegroundColor Cyan
Write-Host 'The address will be filled in for you. Type the password, complete any second factor,'
Write-Host 'and press Log in. The probe takes over from there and writes its artifacts on exit.'
Write-Host ''
Write-Host "Profile : $ProfileDir" -ForegroundColor DarkGray
Write-Host "Output : $out" -ForegroundColor DarkGray
Write-Host ''

$arguments = @(
    'capture',
    '--url', $Url,
    '--profile-dir', $ProfileDir,
    '--headed',
    '--user', $Address,
    '--wait-seconds', '3600',
    '--out', $out
)

if ($AllowSend) {
    $arguments += '--allow-send'
}

& $probe @arguments
$exitCode = $LASTEXITCODE

Write-Host ''
switch ($exitCode) {
    0 { Write-Host 'Capture finished.' -ForegroundColor Green }
    2 { Write-Host 'The login was not completed within the wait window.' -ForegroundColor Yellow }
    1 { Write-Host 'The capture failed. See the log above.' -ForegroundColor Red }
    default { Write-Host "The probe exited with code $exitCode." -ForegroundColor Yellow }
}

Write-Host "Artifacts: $out" -ForegroundColor Cyan
Write-Host 'Treat that directory as confidential: it contains message content.'
