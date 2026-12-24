#!/usr/bin/env python3
"""Local source manifest, short-command remote orphan cleanup, and PowerShell helpers."""

from __future__ import annotations

import os
from pathlib import Path
from typing import Any, Callable, Sequence

PRUNE_ROOTS: tuple[str, ...] = ("apps/windows/src", "apps/windows/tests")
PRUNE_EXTENSIONS: tuple[str, ...] = (".cs", ".xaml")
EXCLUDED_DIRS: frozenset[str] = frozenset({"bin", "obj"})
MAX_INLINE_PS_LEN: int = 1800


def build_sync_command(cli: Path, host: str, repo_root: Path, workspace: str) -> list[str]:
    return [
        str(cli), "sync", host, str(repo_root),
        "--workspace", workspace, "--path", "apps/windows",
        "--exclude", "bin", "--exclude", "obj", "--exclude", ".vs", "--exclude", "*.user", "--json",
    ]


def _normalize_managed_rel_path(raw: str, *, strict: bool) -> str | None:
    norm = raw.replace("\\", "/").strip()
    if not norm:
        return None
    if "\n" in norm or "\r" in norm:
        if strict:
            raise ValueError(f"Unsupported newline in manifest entry: {norm!r}")
        return None
    parts = norm.split("/")
    if norm.startswith("/") or ".." in parts or ":" in parts[0]:
        if strict:
            raise ValueError(f"Unsafe manifest path: {norm!r}")
        return None
    if any(seg.lower() in EXCLUDED_DIRS for seg in parts[:-1]):
        return None
    if not norm.lower().endswith(PRUNE_EXTENSIONS):
        return None
    if not any(norm.lower().startswith(f"{root.lower()}/") for root in PRUNE_ROOTS):
        return None
    return norm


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


def sanitize_manifest(manifest: Sequence[str]) -> list[str]:
    cleaned: list[str] = []
    for raw in manifest:
        norm = _normalize_managed_rel_path(raw, strict=True)
        if norm is not None:
            cleaned.append(norm)
    unique = sorted(set(cleaned))
    if not unique:
        raise ValueError("Refusing to prune with empty local source manifest.")
    return unique


def build_remote_list_command() -> str:
    """Build a short single-line (< 500 chars) PowerShell command listing remote .cs/.xaml paths."""
    roots_literal = ",".join(f"'{r.replace('/', chr(92))}'" for r in PRUNE_ROOTS)
    return (
        "$ErrorActionPreference='Stop';"
        "$b=(Get-Location).ProviderPath.TrimEnd('\\','/');"
        f"@({roots_literal})|%{{$p=Join-Path $b $_;if(Test-Path -LiteralPath $p){{"
        "Get-ChildItem -LiteralPath $p -Recurse -File|"
        "?{($_.Extension -ieq '.cs' -or $_.Extension -ieq '.xaml') -and $_.FullName -notmatch '(^|[\\\\/])(bin|obj)([\\\\/]|$)'}|"
        "%{$_.FullName.Substring($b.Length+1).Replace('\\','/')}}}"
    )


def compute_orphan_paths(remote_lines: Sequence[str], local_manifest: Sequence[str]) -> list[str]:
    """Compute sorted remote orphan paths strictly under apps/windows/{src,tests} excluding bin/obj."""
    keep_clean = sanitize_manifest(local_manifest)
    keep_lower = {p.lower() for p in keep_clean}

    orphans: dict[str, str] = {}
    for line in remote_lines:
        norm = _normalize_managed_rel_path(str(line), strict=False)
        if norm is None:
            continue
        key = norm.lower()
        if key not in keep_lower:
            orphans[key] = norm
    return sorted(orphans.values())


def _ps_single_quote(path: str) -> str:
    return "'" + path.replace("/", "\\").replace("'", "''") + "'"


def build_orphan_delete_chunks(orphans: Sequence[str], max_cmd_len: int = MAX_INLINE_PS_LEN) -> list[str]:
    """Pack orphan file deletions into single-line PowerShell commands strictly under max_cmd_len."""
    if not orphans:
        return []

    validated: list[str] = []
    for raw in orphans:
        norm = _normalize_managed_rel_path(raw, strict=True)
        if norm is None:
            raise ValueError(f"Refusing to delete non-managed orphan path: {raw!r}")
        validated.append(norm)

    prefix = "$ErrorActionPreference='Stop';@("
    suffix = ")|%{if(Test-Path -LiteralPath $_){Remove-Item -LiteralPath $_ -Force}}"
    overhead = len(prefix) + len(suffix)
    if max_cmd_len <= overhead + 16:
        raise ValueError(f"max_cmd_len={max_cmd_len} is too small for PowerShell delete template")

    chunks: list[str] = []
    current: list[str] = []
    current_len = overhead

    for path in sorted(set(validated)):
        lit = _ps_single_quote(path)
        added = len(lit) + (1 if current else 0)
        if current and current_len + added > max_cmd_len:
            chunks.append(prefix + ",".join(current) + suffix)
            current = [lit]
            current_len = overhead + len(lit)
        else:
            if overhead + len(lit) > max_cmd_len:
                raise ValueError(f"Single orphan path exceeds max_cmd_len={max_cmd_len}: {path}")
            current.append(lit)
            current_len += added

    if current:
        chunks.append(prefix + ",".join(current) + suffix)
    return chunks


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
        list_cmd = build_remote_list_command()
    except ValueError as exc:
        raise error_cls(step="prune-orphans", exit_code=2, message=str(exc)) from exc

    list_res = run_remote_exec_fn(
        cli, host, workspace, list_cmd,
        step="prune-orphans-list", timeout_secs=timeout_secs, dry_run=dry_run,
        max_retries=max_retries,
        display_cmd=f"list remote .cs/.xaml under apps/windows/{{src,tests}} (local manifest={len(manifest)})",
    )
    if dry_run:
        return remote_root

    remote_lines = list_res.get("lines") if isinstance(list_res, dict) else []
    if not isinstance(remote_lines, list):
        remote_lines = []

    try:
        orphans = compute_orphan_paths(remote_lines, manifest)
        delete_chunks = build_orphan_delete_chunks(orphans)
    except ValueError as exc:
        raise error_cls(step="prune-orphans", exit_code=2, message=str(exc)) from exc

    if not delete_chunks:
        print(f"       [PRUNE] 0 orphan(s) detected (local manifest={len(manifest)}); skipping remote delete.")
        return remote_root

    print(f"       [PRUNE] deleting {len(orphans)} orphan(s) in {len(delete_chunks)} short chunk(s)...")
    for idx, chunk_cmd in enumerate(delete_chunks, start=1):
        run_remote_exec_fn(
            cli, host, workspace, chunk_cmd,
            step=f"prune-orphans-delete-{idx}", timeout_secs=timeout_secs, dry_run=False,
            max_retries=max_retries,
            display_cmd=f"delete orphan chunk {idx}/{len(delete_chunks)} ({len(chunk_cmd)} chars)",
        )
    return remote_root
