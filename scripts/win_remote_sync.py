#!/usr/bin/env python3
"""Local source manifest, remote orphan cleanup, and PowerShell command helpers."""

from __future__ import annotations

import base64
import os
from pathlib import Path
from typing import Any, Callable, Sequence

PRUNE_ROOTS: tuple[str, ...] = ("apps/windows/src", "apps/windows/tests")
PRUNE_EXTENSIONS: tuple[str, ...] = (".cs", ".xaml")
EXCLUDED_DIRS: frozenset[str] = frozenset({"bin", "obj"})


def build_sync_command(cli: Path, host: str, repo_root: Path, workspace: str) -> list[str]:
    return [
        str(cli), "sync", host, str(repo_root),
        "--workspace", workspace, "--path", "apps/windows",
        "--exclude", "bin", "--exclude", "obj", "--exclude", ".vs", "--exclude", "*.user", "--json",
    ]


def build_local_source_manifest(repo_root: Path) -> list[str]:
    """Collect sorted POSIX paths of .cs/.xaml sources under apps/windows/{src,tests}, excluding bin/obj."""
    entries: set[str] = set()
    root_resolved = repo_root.resolve()
    for rel_root in PRUNE_ROOTS:
        base_dir = root_resolved / rel_root
        if not base_dir.is_dir():
            continue
        for dirpath, dirnames, filenames in os.walk(base_dir, followlinks=False):
            dirnames[:] = sorted(d for d in dirnames if d.lower() not in EXCLUDED_DIRS)
            current_dir = Path(dirpath)
            for filename in sorted(filenames):
                if not filename.lower().endswith(PRUNE_EXTENSIONS):
                    continue
                rel = (current_dir / filename).relative_to(root_resolved).as_posix()
                if "\n" in rel or "\r" in rel:
                    raise ValueError(f"Unsupported newline in source path: {rel!r}")
                entries.add(rel)

    manifest = sorted(entries)
    if not manifest:
        raise ValueError(
            f"Refusing to build empty source manifest under {root_resolved} "
            f"for roots {PRUNE_ROOTS}"
        )
    return manifest


def build_orphan_prune_command(manifest: Sequence[str]) -> str:
    """Build a PowerShell script that deletes remote orphan .cs/.xaml files outside `manifest`."""
    cleaned: list[str] = []
    for raw in manifest:
        norm = raw.replace("\\", "/").strip()
        if not norm:
            continue
        if "\n" in norm or "\r" in norm:
            raise ValueError(f"Unsupported newline in manifest entry: {norm!r}")
        parts = norm.split("/")
        if norm.startswith("/") or ".." in parts or ":" in parts[0]:
            raise ValueError(f"Unsafe manifest path: {norm!r}")
        if any(seg.lower() in EXCLUDED_DIRS for seg in parts[:-1]):
            continue
        if not norm.lower().endswith(PRUNE_EXTENSIONS):
            continue
        if not any(norm.lower().startswith(f"{root.lower()}/") for root in PRUNE_ROOTS):
            continue
        cleaned.append(norm)

    cleaned = sorted(set(cleaned))
    if not cleaned:
        raise ValueError("Refusing to build orphan prune command with empty manifest.")

    encoded = base64.b64encode("\n".join(cleaned).encode("utf-8")).decode("ascii")
    roots_literal = ", ".join(f"'{r.replace('/', chr(92))}'" for r in PRUNE_ROOTS)

    lines = [
        "$ErrorActionPreference = 'Stop'",
        "$base = (Get-Location).ProviderPath.TrimEnd('\\', '/')",
        "$keep = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)",
        f"$manifest = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{encoded}'))",
        "foreach ($line in ($manifest -split [char]10)) {",
        "    $entry = $line.Trim()",
        "    if ($entry) { [void]$keep.Add($entry.Replace('\\', '/')) }",
        "}",
        "if ($keep.Count -eq 0) { throw 'Refusing to prune with empty local source manifest.' }",
        f"$targets = @({roots_literal})",
        "$exts = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)",
        "[void]$exts.Add('.cs')",
        "[void]$exts.Add('.xaml')",
        "$removed = 0",
        "foreach ($relRoot in $targets) {",
        "    $fullRoot = Join-Path $base $relRoot",
        "    if (-not (Test-Path -LiteralPath $fullRoot)) { continue }",
        "    $rootPrefix = (Resolve-Path -LiteralPath $fullRoot).ProviderPath.TrimEnd('\\', '/')",
        "    $relRootNorm = $relRoot.Replace('\\', '/')",
        "    $stack = [System.Collections.Generic.Stack[string]]::new()",
        "    $stack.Push($rootPrefix)",
        "    while ($stack.Count -gt 0) {",
        "        $dir = $stack.Pop()",
        "        foreach ($item in (Get-ChildItem -LiteralPath $dir -Force)) {",
        "            if ($item.PSIsContainer) {",
        "                if ($item.Name -ieq 'bin' -or $item.Name -ieq 'obj') { continue }",
        "                $stack.Push($item.FullName)",
        "                continue",
        "            }",
        "            if (-not $exts.Contains($item.Extension)) { continue }",
        "            $sub = $item.FullName.Substring($rootPrefix.Length).TrimStart('\\', '/').Replace('\\', '/')",
        "            $rel = $relRootNorm + '/' + $sub",
        "            if (-not $keep.Contains($rel)) {",
        "                Write-Output ('[PRUNE] ' + $rel)",
        "                Remove-Item -LiteralPath $item.FullName -Force",
        "                $removed++",
        "            }",
        "        }",
        "    }",
        "}",
        "Write-Output ('[PRUNE-DONE] removed=' + $removed + ' kept=' + $keep.Count)",
    ]
    return "\n".join(lines)


def build_cargo_path_command(command: str) -> str:
    """Prepend ~/.cargo/bin to PowerShell $env:Path without backslash-escaped double quotes."""
    return "$env:Path = $env:USERPROFILE + '\\.cargo\\bin;' + $env:Path; " + command


def sync_and_prune_windows(
    *,
    cli: Path,
    host: str,
    workspace: str,
    repo_root: Path,
    remote_root: str,
    timeout_secs: int,
    dry_run: bool,
    max_retries: int,
    run_cli_fn: Callable[..., tuple[int, str, str, Any | None]],
    run_remote_exec_fn: Callable[..., Any | None],
    error_cls: type[Exception],
    extract_details_fn: Callable[[str, str, Any | None], str],
) -> str:
    sync_cmd = build_sync_command(cli, host, repo_root, workspace)
    print("[STEP] sync: syncing apps/windows to remote workspace...")
    rc, stdout, stderr, parsed = run_cli_fn(
        sync_cmd, step="sync", timeout_secs=timeout_secs, dry_run=dry_run, max_retries=max_retries
    )
    if not dry_run:
        if rc != 0:
            raise error_cls(
                step="sync", exit_code=rc, message="portico sync failed.",
                details=extract_details_fn(stdout, stderr, parsed),
            )
        if isinstance(parsed, dict):
            if parsed.get("remote_dir"):
                remote_root = str(parsed["remote_dir"]).rstrip("\\/")
            print(
                f"       synced files={parsed.get('files_synced')} "
                f"bytes={parsed.get('archive_bytes')} duration_ms={parsed.get('duration_ms')}"
            )

    try:
        manifest = build_local_source_manifest(repo_root)
        prune_cmd = build_orphan_prune_command(manifest)
    except ValueError as exc:
        raise error_cls(step="prune-orphans", exit_code=2, message=str(exc)) from exc

    display_cmd = (
        f"prune orphan .cs/.xaml under apps/windows/{{src,tests}} "
        f"(excluding bin/obj; manifest={len(manifest)} files)"
    )
    run_remote_exec_fn(
        cli, host, workspace, prune_cmd,
        step="prune-orphans", timeout_secs=timeout_secs, dry_run=dry_run,
        max_retries=max_retries, display_cmd=display_cmd,
    )
    return remote_root
