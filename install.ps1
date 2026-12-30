[CmdletBinding()]
param(
    [switch]$FromSource,
    [switch]$SelfContained,
    [string]$Version = "latest",
    [string]$InstallDir = (Join-Path $env:USERPROFILE ".gemini\config\plugins\windows-computer-use"),
    [switch]$NoShortcut
)

$ErrorActionPreference = "Stop"

$RepoOwner = "jupchurch0907"
$RepoName = "DeepLink"
$AssetName = "DeepLink-win-x64.zip"
$ChecksumName = "DeepLink-win-x64.zip.sha256"

function Write-Step([string]$Message) {
    Write-Host "[DeepLink] $Message" -ForegroundColor Cyan
}

function Write-Warn([string]$Message) {
    Write-Host "[DeepLink] $Message" -ForegroundColor Yellow
}

function Stop-RunningHost {
    param([switch]$Quiet)
    $procs = @(Get-Process -Name "GeminiDesktop" -ErrorAction SilentlyContinue)
    if ($procs.Count -gt 0) {
        if (-not $Quiet) {
            Write-Step "Stopping running DeepLink host before updating files..."
        }
        $procs | Stop-Process -Force -ErrorAction SilentlyContinue
        $procs | Wait-Process -Timeout 5 -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 250
    }
}

function Clear-BinDirectory([string]$BinDest) {
    if (-not (Test-Path -LiteralPath $BinDest)) {
        return
    }

    $maxAttempts = 4
    for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
        Stop-RunningHost -Quiet:($attempt -gt 1)
        try {
            Remove-Item -LiteralPath $BinDest -Recurse -Force -ErrorAction Stop
            return
        } catch {
            if ($attempt -eq $maxAttempts) {
                throw "Could not replace '$BinDest' because a DeepLink process is still locking files (Google Antigravity may have auto-restarted the MCP bridge during the download). Close Google Antigravity and re-run the installer. Original error: $($_.Exception.Message)"
            }
            Start-Sleep -Milliseconds 350
        }
    }
}

function Copy-PluginFiles([string]$SourceRoot, [string]$DestRoot) {
    New-Item -ItemType Directory -Path $DestRoot -Force | Out-Null

    $rootFiles = @("plugin.json", "README.md", "LICENSE", "uninstall.ps1")
    foreach ($file in $rootFiles) {
        $srcFile = Join-Path $SourceRoot $file
        if (Test-Path $srcFile) {
            Copy-Item -Path $srcFile -Destination (Join-Path $DestRoot $file) -Force
        }
    }

    $dirs = @("agents", "assets", "rules", "skills")
    foreach ($dir in $dirs) {
        $srcDir = Join-Path $SourceRoot $dir
        $dstDir = Join-Path $DestRoot $dir
        if (Test-Path $srcDir) {
            New-Item -ItemType Directory -Path $dstDir -Force | Out-Null
            Copy-Item -Path (Join-Path $srcDir "*") -Destination $dstDir -Recurse -Force
        }
    }
}

function Write-McpConfig([string]$PluginRoot, [string]$ExePath) {
    $escapedExe = $ExePath.Replace('\', '\\').Replace('"', '\"')
    $json = @"
{
  "mcpServers": {
    "desktop": {
      "command": "$escapedExe",
      "args": ["--mcp"],
      "tools": {
        "desktop_see_screen": { "eager": true },
        "desktop_read_ui": { "eager": true },
        "desktop_click": { "eager": true },
        "desktop_type": { "eager": true },
        "desktop_run_actions": { "eager": true },
        "desktop_pause_for_user": { "eager": true },
        "desktop_end_session": { "eager": true }
      }
    }
  }
}
"@
    $mcpConfigPath = Join-Path $PluginRoot "mcp_config.json"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($mcpConfigPath, $json + "`r`n", $utf8NoBom)
    Write-Step "Wrote local MCP config: $mcpConfigPath"
}

function New-StartMenuShortcut([string]$ExePath) {
    try {
        $programsDir = [Environment]::GetFolderPath("Programs")
        if (-not $programsDir) { return }
        $shortcutPath = Join-Path $programsDir "DeepLink Control Panel.lnk"
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($shortcutPath)
        $shortcut.TargetPath = $ExePath
        $shortcut.WorkingDirectory = Split-Path -Parent $ExePath
        $shortcut.Description = "DeepLink Control Panel for Google Antigravity"
        $shortcut.Save()
        Write-Step "Created Start Menu shortcut: $shortcutPath"
    } catch {
        Write-Warn "Could not create Start Menu shortcut: $($_.Exception.Message)"
    }
}

# Verify Windows environment
if ($env:OS -ne "Windows_NT") {
    throw "DeepLink only supports Windows 10 and Windows 11 (64-bit)."
}

# Resolve candidate local source directory
$LocalRoot = $null
if ($PSScriptRoot -and (Test-Path (Join-Path $PSScriptRoot "plugin.json"))) {
    $LocalRoot = $PSScriptRoot
} elseif (Test-Path (Join-Path (Get-Location).Path "plugin.json")) {
    $LocalRoot = (Get-Location).Path
}

$TempDir = $null
try {
    Stop-RunningHost

    if ($FromSource) {
        if (-not $LocalRoot -or -not (Test-Path (Join-Path $LocalRoot "src\GeminiDesktop\GeminiDesktop.csproj"))) {
            throw "Source project not found. Run install.ps1 -FromSource from the cloned DeepLink repository root."
        }

        $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
        if (-not $dotnetCmd) {
            throw ".NET 9 SDK is required to build from source. Download it from https://dotnet.microsoft.com/download/dotnet/9.0"
        }

        $csproj = Join-Path $LocalRoot "src\GeminiDesktop\GeminiDesktop.csproj"
        $binDest = Join-Path $InstallDir "bin"
        Clear-BinDirectory -BinDest $binDest
        New-Item -ItemType Directory -Path $binDest -Force | Out-Null

        Write-Step "Publishing DeepLink from source..."
        if ($SelfContained) {
            & dotnet publish $csproj -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $binDest
        } else {
            & dotnet publish $csproj -c Release -o $binDest --no-self-contained
        }
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed with exit code $LASTEXITCODE."
        }

        Copy-PluginFiles -SourceRoot $LocalRoot -DestRoot $InstallDir
    }
    elseif ($LocalRoot -and (Test-Path (Join-Path $LocalRoot "bin\GeminiDesktop.exe"))) {
        Write-Step "Installing DeepLink from local release package: $LocalRoot"
        Copy-PluginFiles -SourceRoot $LocalRoot -DestRoot $InstallDir

        $binSrc = Join-Path $LocalRoot "bin"
        $binDest = Join-Path $InstallDir "bin"
        Clear-BinDirectory -BinDest $binDest
        Copy-Item -LiteralPath $binSrc -Destination $binDest -Recurse -Force
    }
    else {
        Write-Step "Checking GitHub Releases for $RepoOwner/$RepoName ($Version)..."
        $apiUrl = if ($Version -eq "latest") {
            "https://api.github.com/repos/$RepoOwner/$RepoName/releases/latest"
        } else {
            "https://api.github.com/repos/$RepoOwner/$RepoName/releases/tags/$Version"
        }

        $headers = @{
            "User-Agent" = "DeepLink-Installer"
            "Accept"     = "application/vnd.github+json"
        }

        try {
            $release = Invoke-RestMethod -Uri $apiUrl -Headers $headers
        } catch {
            $statusCode = $null
            if ($_.Exception.Response -and $_.Exception.Response.StatusCode) {
                $statusCode = [int]$_.Exception.Response.StatusCode
            }
            if ($statusCode -eq 404) {
                throw "No prebuilt GitHub Release was found for '$Version'. To build locally instead, clone https://github.com/$RepoOwner/$RepoName.git and run .\install.ps1 -FromSource (requires .NET 9 SDK)."
            }
            throw "Failed to query GitHub Releases: $($_.Exception.Message)"
        }

        $zipAsset = $release.assets | Where-Object { $_.name -eq $AssetName } | Select-Object -First 1
        if (-not $zipAsset) {
            throw "Release '$($release.tag_name)' does not include '$AssetName'."
        }

        $TempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("DeepLink-Install-" + [guid]::NewGuid().ToString("N"))
        New-Item -ItemType Directory -Path $TempDir -Force | Out-Null

        $zipPath = Join-Path $TempDir $AssetName
        Write-Step "Downloading $($release.tag_name) ($AssetName)..."
        Invoke-WebRequest -Uri $zipAsset.browser_download_url -OutFile $zipPath -UseBasicParsing -Headers @{ "User-Agent" = "DeepLink-Installer" }

        $checksumAsset = $release.assets | Where-Object { $_.name -eq $ChecksumName } | Select-Object -First 1
        if ($checksumAsset) {
            $checksumPath = Join-Path $TempDir $ChecksumName
            Invoke-WebRequest -Uri $checksumAsset.browser_download_url -OutFile $checksumPath -UseBasicParsing -Headers @{ "User-Agent" = "DeepLink-Installer" }
            $expectedHash = ((Get-Content -Path $checksumPath -Raw).Trim() -split '\s+')[0].ToLowerInvariant()
            $actualHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($expectedHash -ne $actualHash) {
                throw "SHA-256 checksum mismatch! Expected $expectedHash, got $actualHash."
            }
            Write-Step "Verified SHA-256 checksum."
        }

        $extractDir = Join-Path $TempDir "extracted"
        Write-Step "Extracting release archive..."
        Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

        $packageRoot = $extractDir
        if (-not (Test-Path (Join-Path $packageRoot "plugin.json"))) {
            $nested = Get-ChildItem -Path $extractDir -Directory | Select-Object -First 1
            if ($nested -and (Test-Path (Join-Path $nested.FullName "plugin.json"))) {
                $packageRoot = $nested.FullName
            }
        }

        if (-not (Test-Path (Join-Path $packageRoot "bin\GeminiDesktop.exe"))) {
            throw "Extracted release archive is missing bin\GeminiDesktop.exe."
        }

        Copy-PluginFiles -SourceRoot $packageRoot -DestRoot $InstallDir

        $binDest = Join-Path $InstallDir "bin"
        Clear-BinDirectory -BinDest $binDest
        Copy-Item -LiteralPath (Join-Path $packageRoot "bin") -Destination $binDest -Recurse -Force
    }

    $exePath = Join-Path $InstallDir "bin\GeminiDesktop.exe"
    if (-not (Test-Path $exePath)) {
        throw "Installation finished without finding $exePath."
    }

    Write-McpConfig -PluginRoot $InstallDir -ExePath $exePath

    if (-not $NoShortcut) {
        New-StartMenuShortcut -ExePath $exePath
    }

    Write-Host ""
    Write-Host "DeepLink installed successfully!" -ForegroundColor Green
    Write-Host "  Plugin path : $InstallDir"
    Write-Host "  Host binary : $exePath"
    Write-Host ""
    Write-Host "Next steps:" -ForegroundColor White
    Write-Host "  1. Open or restart Google Antigravity."
    Write-Host "  2. Open Plugins > Installed and verify 'DeepLink' is enabled."
    Write-Host "  3. Try prompting: 'Take a look at all my screens and tell me what I have open.'"
    Write-Host ""
}
finally {
    if ($TempDir -and (Test-Path $TempDir)) {
        Remove-Item -Path $TempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
