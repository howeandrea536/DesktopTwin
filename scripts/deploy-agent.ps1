[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    [switch]$StopApp,
    [switch]$StartApp
)

$ErrorActionPreference = 'Stop'
$principal = New-Object Security.Principal.WindowsPrincipal(
    [Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this script from an elevated PowerShell."
}

$repoRoot = Split-Path $PSScriptRoot -Parent
$builtAgent = Join-Path $repoRoot "src\DesktopTwin\obj\$Configuration\net10.0-windows10.0.19041.0\DesktopTwin.Agent.exe"
$targetDirectory = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'DesktopTwin\Agent'
$targetAgent = Join-Path $targetDirectory 'DesktopTwin.Agent.exe'
$appExe = Join-Path $repoRoot "src\DesktopTwin\bin\$Configuration\net10.0-windows10.0.19041.0\DesktopTwin.exe"

if (-not (Test-Path $builtAgent)) {
    throw "Built agent not found: $builtAgent. Build the solution first."
}

if ($StopApp) {
    Get-Process DesktopTwin -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 2
}

Get-Process DesktopTwin.Agent -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2

New-Item -ItemType Directory -Path $targetDirectory -Force | Out-Null
$copied = $false
for ($attempt = 1; $attempt -le 10; $attempt++) {
    try {
        Copy-Item $builtAgent $targetAgent -Force
        $copied = $true
        break
    }
    catch [System.IO.IOException] {
        Write-Warning "Agent is still locked (attempt $attempt). Stopping it again..."
        Get-Process DesktopTwin.Agent -ErrorAction SilentlyContinue | Stop-Process -Force
        Start-Sleep -Seconds 2
    }
}

if (-not $copied) {
    throw "Could not replace $targetAgent. Stop DesktopTwin and run this script again."
}

$sourceHash = (Get-FileHash $builtAgent -Algorithm SHA256).Hash
$targetHash = (Get-FileHash $targetAgent -Algorithm SHA256).Hash
if ($sourceHash -ne $targetHash) {
    throw "Agent hash mismatch after copy."
}

Write-Host "Deployed agent: $targetAgent"
Write-Host "SHA256: $targetHash"
Write-Host "Restart the child session (logoff + start) so the new agent starts with the MCP control pipe."

if ($StartApp) {
    Start-Process -FilePath $appExe -WorkingDirectory (Split-Path $appExe) | Out-Null
    Write-Host "Started: $appExe"
}
