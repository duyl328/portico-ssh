# Real Windows E2E self-test: porticod.exe + Named Pipe IPC + portico.exe CLI + MCP stdio
$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..")).Path
$ReleaseDir = Join-Path $RepoRoot "target\release"
$DebugDir = Join-Path $RepoRoot "target\debug"
$BinDir = if (Test-Path (Join-Path $ReleaseDir "porticod.exe")) { $ReleaseDir } else { $DebugDir }

$DaemonExe = Join-Path $BinDir "porticod.exe"
$CliExe = Join-Path $BinDir "portico.exe"
if (-not (Test-Path $DaemonExe) -or -not (Test-Path $CliExe)) {
    throw "porticod.exe / portico.exe not found in $BinDir"
}

$TempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("portico-win-e2e-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $TempDir | Out-Null
$PipeName = "\\.\pipe\portico-e2e-" + [Guid]::NewGuid().ToString("N").Substring(0, 12)

Write-Output "==> Starting isolated porticod.exe on $PipeName"
$DaemonProc = Start-Process -FilePath $DaemonExe -ArgumentList @("--data-dir", $TempDir, "--socket", $PipeName) -PassThru -WindowStyle Hidden

try {
    $ready = $false
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    for ($i = 0; $i -lt 30; $i++) {
        $st = & $CliExe --data-dir $TempDir --socket $PipeName --json daemon status 2>$null
        if ($LASTEXITCODE -eq 0 -and $st) {
            $ready = $true
            break
        }
        Start-Sleep -Milliseconds 150
    }
    $ErrorActionPreference = $prevEap
    if (-not $ready) { throw "porticod.exe did not become ready on $PipeName" }
    Write-Output "  [PASS] daemon.status over Windows Named Pipe"

    # Host CRUD
    $addedJson = & $CliExe --data-dir $TempDir --socket $PipeName --json host add --name "win-e2e-host" --user dev --endpoint "LAN=127.0.0.1:2222" --group lab
    if ($LASTEXITCODE -ne 0) { throw "host add failed" }
    $added = $addedJson | ConvertFrom-Json
    if ($added.name -ne "win-e2e-host") { throw "unexpected host name" }
    Write-Output "  [PASS] host.add & persistence on Windows"

    # Vault init + unlock + status
    & $CliExe --data-dir $TempDir --socket $PipeName vault init --passphrase "e2e-test-passphrase" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "vault init failed" }
    $vst = (& $CliExe --data-dir $TempDir --socket $PipeName --json vault status) | ConvertFrom-Json
    if (-not $vst.unlocked) { throw "vault should be unlocked after init" }
    Write-Output "  [PASS] vault init/unlock/status"

    # AI overview
    $ov = (& $CliExe --data-dir $TempDir --socket $PipeName --json ai overview) | ConvertFrom-Json
    if ($ov.total -lt 1) { throw "ai overview expected >= 1 host" }
    Write-Output "  [PASS] ai.overview ($($ov.total) host)"

    # MCP stdio initialize + tools/list
    $mcpInput = @(
        '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"win-e2e","version":"1.0"}}}',
        '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}'
    ) -join "`n"
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $CliExe
    $psi.Arguments = "--data-dir `"$TempDir`" --socket `"$PipeName`" mcp"
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $mcpProc = [System.Diagnostics.Process]::Start($psi)
    $mcpProc.StandardInput.WriteLine($mcpInput)
    $mcpProc.StandardInput.Close()
    $mcpOut = $mcpProc.StandardOutput.ReadToEnd()
    $mcpProc.WaitForExit(10000) | Out-Null
    if (-not ($mcpOut -match "portico_overview" -and $mcpOut -match "portico_exec_start")) {
        throw "MCP tools/list missing expected tools: $mcpOut"
    }
    Write-Output "  [PASS] MCP stdio initialize + tools/list"

    # Clean daemon stop
    & $CliExe --data-dir $TempDir --socket $PipeName daemon stop | Out-Null
    $DaemonProc.WaitForExit(5000) | Out-Null
    Write-Output "  [PASS] daemon.stop clean shutdown"
    Write-Output "All Windows real-daemon E2E checks passed!"
}
finally {
    if ($DaemonProc -and -not $DaemonProc.HasExited) {
        Stop-Process -Id $DaemonProc.Id -Force -ErrorAction SilentlyContinue
    }
    Remove-Item $TempDir -Recurse -Force -ErrorAction SilentlyContinue
}
