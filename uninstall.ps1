[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:USERPROFILE ".gemini\config\plugins\windows-computer-use"),
    [switch]$RemoveSettings
)

$ErrorActionPreference = "Stop"

Write-Host "[DeepLink] Stopping running DeepLink host if active..." -ForegroundColor Cyan
$procs = Get-Process -Name "GeminiDesktop" -ErrorAction SilentlyContinue
if ($procs) {
    $procs | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 600
}

if (Test-Path $InstallDir) {
    Write-Host "[DeepLink] Removing plugin directory: $InstallDir" -ForegroundColor Cyan
    Remove-Item -Path $InstallDir -Recurse -Force
} else {
    Write-Host "[DeepLink] Plugin directory not found at $InstallDir" -ForegroundColor Yellow
}

$programsDir = [Environment]::GetFolderPath("Programs")
if ($programsDir) {
    $shortcutPath = Join-Path $programsDir "DeepLink Control Panel.lnk"
    if (Test-Path $shortcutPath) {
        Remove-Item -Path $shortcutPath -Force
        Write-Host "[DeepLink] Removed Start Menu shortcut." -ForegroundColor Cyan
    }
}

if ($RemoveSettings) {
    $settingsDir = Join-Path $env:LOCALAPPDATA "GeminiDesktop"
    if (Test-Path $settingsDir) {
        Remove-Item -Path $settingsDir -Recurse -Force
        Write-Host "[DeepLink] Removed saved settings: $settingsDir" -ForegroundColor Cyan
    }
}

Write-Host ""
Write-Host "DeepLink has been uninstalled. Restart Antigravity to refresh your plugin list." -ForegroundColor Green
