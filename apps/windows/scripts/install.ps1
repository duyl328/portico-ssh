# Portico for Windows — User-Space Installer (Zero Admin / Zero UAC)
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Portico")
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..")).Path
$BinDir = Join-Path $InstallDir "bin"
$AppDir = Join-Path $InstallDir "app"

Write-Host "==> Building Rust control plane (porticod.exe + portico.exe)..."
Push-Location $RepoRoot
try {
    cargo build --release -p portico-daemon -p portico-cli
    if ($LASTEXITCODE -ne 0) { throw "cargo build failed" }
} finally {
    Pop-Location
}

# Stop running Portico / porticod processes gracefully so Windows file locks don't block upgrade
Stop-Process -Name "Portico","porticod" -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600

Write-Host "==> Building native Windows WPF app (net10.0-windows)..."
dotnet build (Join-Path $RepoRoot "apps\windows\src\Portico.Windows\Portico.Windows.csproj") -c Release -o $AppDir
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }

New-Item -ItemType Directory -Force -Path $BinDir | Out-Null
Copy-Item (Join-Path $RepoRoot "target\release\porticod.exe") (Join-Path $BinDir "porticod.exe") -Force
Copy-Item (Join-Path $RepoRoot "target\release\portico.exe") (Join-Path $BinDir "portico.exe") -Force
# Short `pssh` shim delegating to `portico.exe` with zero duplicate binary size
Set-Content -Path (Join-Path $BinDir "pssh.cmd") -Value "@echo off`r`n`"%~dp0portico.exe`" %*" -Encoding Ascii

# Bundle prebuilt static Linux SFTP helpers (OpenWrt/Dropbear/Alpine injection) alongside porticod.exe
$HelperSrcDirs = @(
    (Join-Path $RepoRoot "dist\helpers"),
    (Join-Path $RepoRoot "apps\macos\Resources\helpers")
)
$HelperDstDir = Join-Path $BinDir "helpers"
$CopiedHelpers = 0
foreach ($srcDir in $HelperSrcDirs) {
    if (Test-Path $srcDir) {
        $files = Get-ChildItem -Path $srcDir -Filter "portico-sftp-helper-*" -File -ErrorAction SilentlyContinue
        if ($files.Count -gt 0) {
            New-Item -ItemType Directory -Force -Path $HelperDstDir | Out-Null
            foreach ($f in $files) {
                Copy-Item $f.FullName (Join-Path $HelperDstDir $f.Name) -Force
                $CopiedHelpers++
            }
            break
        }
    }
}
if ($CopiedHelpers -gt 0) {
    Write-Host "==> Bundled $CopiedHelpers static SFTP helper binary(ies) into $HelperDstDir"
} else {
    Write-Host "==> Note: no prebuilt portico-sftp-helper-* binaries found in dist\helpers (SFTP shell fallback remains active)"
}

# Keep Rust CLI/daemon exclusively in $BinDir to avoid NTFS case-insensitive collision
# between WPF GUI `Portico.exe` and Rust CLI `portico.exe` inside $AppDir.
$StaleDaemonInApp = Join-Path $AppDir "porticod.exe"
if (Test-Path $StaleDaemonInApp) {
    Remove-Item $StaleDaemonInApp -Force
}

# Add user bin directory to User PATH idempotently
$UserPath = [Environment]::GetEnvironmentVariable("Path", "User")
if (-not ($UserPath -split ";" | Where-Object { $_ -eq $BinDir })) {
    $NewPath = if ([string]::IsNullOrWhiteSpace($UserPath)) { $BinDir } else { "$UserPath;$BinDir" }
    [Environment]::SetEnvironmentVariable("Path", $NewPath, "User")
    Write-Host "==> Added $BinDir to User PATH"
}

# Create Start Menu shortcut (no admin required)
$StartMenuDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
$ShortcutPath = Join-Path $StartMenuDir "Portico.lnk"
$WshShell = New-Object -ComObject WScript.Shell
$Shortcut = $WshShell.CreateShortcut($ShortcutPath)
$Shortcut.TargetPath = Join-Path $AppDir "Portico.exe"
$Shortcut.WorkingDirectory = $AppDir
$Shortcut.Description = "Portico — Native SSH Control Plane"
$Shortcut.Save()

Write-Host "==> Installed Portico to $InstallDir"
Write-Host "    GUI : $(Join-Path $AppDir 'Portico.exe')"
Write-Host "    CLI : $(Join-Path $BinDir 'portico.exe')"
Write-Host "    Menu: $ShortcutPath"
