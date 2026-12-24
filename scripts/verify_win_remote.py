#!/usr/bin/env python3
"""Zero-dependency remote Windows build, test, and visual QA verification runner.

Uses PORTICO_CLI to:
  1. Sync apps/windows to host '主 windows' workspace 'portico-windows'.
  2. Run `dotnet build apps\\windows\\Portico.Windows.sln -c Release --nologo`.
  3. Run `Portico.Windows.Tests.exe` (unit + DPAPI + ConPTY + STA UI Automation).
  4. Run `Portico.exe --qa-render <remote-qa-dir>`.
  5. Pull the milestone's 6-8 key Light/Dark PNG screenshots back into `--out`.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path
from typing import Any, Callable, Iterable

DEFAULT_HOST = "主 windows"
DEFAULT_WORKSPACE = "portico-windows"
DEFAULT_REMOTE_QA_DIR = "qa-shots-fluent2-verify"
DEFAULT_MAX_RETRIES = 3
DEFAULT_RETRY_BACKOFF_SECS = 2.0

TRANSIENT_SSH_MARKERS: tuple[str, ...] = (
    "ssh_error",
    "ssh error",
    "connection reset by peer",
    "os error 54",
    "broken pipe",
    "os error 32",
    "connection aborted",
    "unexpected eof",
    "channel closed",
    "transport closed",
)

PERMANENT_SSH_MARKERS: tuple[str, ...] = (
    "authentication failed",
    "permission denied",
    "host key verification",
    "no such file or directory",
    "not found in portico host list",
)

# Key Light/Dark visual regression screenshots per milestone (<= 8 for multimodal GapAudit).
MILESTONE_PNGS: dict[str, tuple[str, ...]] = {
    "M1": (
        "01-status-cards-light.png", "02-status-cards-dark.png",
        "05-host-detail-light.png", "06-host-detail-docked-term-dark.png",
        "09-fullscreen-term-dark.png", "13-ai-center-dark.png",
        "15-settings-dark.png", "15b-settings-light.png",
    ),
    "M2": (
        "01-status-cards-light.png", "02-status-cards-dark.png",
        "04-status-list-dark.png", "05-host-detail-light.png",
        "06-host-detail-docked-term-dark.png", "07-host-files-dark.png",
        "09-fullscreen-term-dark.png", "14-tunnels-light.png",
    ),
    "M3": (
        "11-containers-dark.png", "12-commands-light.png",
        "13-ai-center-dark.png", "08-vault-light.png",
        "15-settings-dark.png", "19-dialog-hostform-dark.png",
        "20-dialog-approval-dark.png", "32-dialog-approval-stg-light.png",
    ),
    "M4": (
        "01-status-cards-light.png", "02-status-cards-dark.png",
        "05-host-detail-light.png", "07-host-files-dark.png",
        "09-fullscreen-term-dark.png", "11-containers-dark.png",
        "13-ai-center-dark.png", "15-settings-dark.png",
    ),
}

DEFAULT_KEY_PNGS: tuple[str, ...] = MILESTONE_PNGS["M1"]

DEFAULT_PORTICO_REL_CANDIDATES: tuple[Path, ...] = (
    Path(".gemini/antigravity/worktrees/portico-ssh/self_evolving_command_dictionary/dist/Portico.app/Contents/MacOS/portico"),
)


class RemoteStepError(RuntimeError):
    def __init__(self, step: str, exit_code: int, message: str, details: str = "") -> None:
        super().__init__(message)
        self.step = step
        self.exit_code = exit_code if exit_code != 0 else 1
        self.details = details


def resolve_portico_cli(explicit_cli: str | None) -> Path:
    candidates: list[Path] = []
    if explicit_cli:
        candidates.append(Path(explicit_cli).expanduser())
    env_cli = os.environ.get("PORTICO_CLI", "").strip()
    if env_cli:
        candidates.append(Path(env_cli).expanduser())
    home = Path.home()
    candidates.extend(home / rel for rel in DEFAULT_PORTICO_REL_CANDIDATES)
    which_cli = shutil.which("portico")
    if which_cli:
        candidates.append(Path(which_cli))

    for cand in candidates:
        if cand.is_file() and os.access(cand, os.X_OK):
            return cand.resolve()

    checked = ", ".join(str(c) for c in candidates) or "(none)"
    raise RemoteStepError(
        step="resolve-cli",
        exit_code=2,
        message="Unable to locate executable PORTICO_CLI.",
        details=f"Set PORTICO_CLI env var or pass --cli. Checked: {checked}",
    )


def find_repo_root(explicit_root: str | None) -> Path:
    root = Path(explicit_root).resolve() if explicit_root else Path(__file__).resolve().parent.parent
    if not (root / "apps" / "windows" / "Portico.Windows.sln").is_file():
        raise RemoteStepError(
            step="resolve-repo",
            exit_code=2,
            message=f"Could not find apps/windows/Portico.Windows.sln under {root}",
        )
    return root


def try_parse_json(text: str) -> Any | None:
    stripped = text.strip()
    if not stripped:
        return None
    try:
        return json.loads(stripped)
    except json.JSONDecodeError:
        for start_ch, end_ch in (("{", "}"), ("[", "]")):
            i = stripped.find(start_ch)
            j = stripped.rfind(end_ch)
            if 0 <= i < j:
                try:
                    return json.loads(stripped[i : j + 1])
                except json.JSONDecodeError:
                    continue
        return None


def format_command(cmd: list[str]) -> str:
    return " ".join(subprocess.list2cmdline([part]) if " " in part else part for part in cmd)


def is_transient_ssh_error(rc: int, stdout: str, stderr: str, parsed: Any | None) -> bool:
    """Return True only for transient SSH transport errors, never real remote command failures."""
    remote_exit = parsed.get("exit_code") if isinstance(parsed, dict) else None
    status = parsed.get("status") if isinstance(parsed, dict) else None

    # Real remote process exited non-zero (dotnet build / tests / --qa-render): never mask or retry.
    if isinstance(remote_exit, int) and not isinstance(remote_exit, bool) and remote_exit != 0:
        return False

    has_error_field = isinstance(parsed, dict) and bool(parsed.get("error") or parsed.get("errors"))
    if not (rc != 0 or status not in (None, "ok") or has_error_field):
        return False

    # Inspect transport/CLI error surfaces only (never remote command `lines` stdout).
    diag_parts: list[str] = []
    if stderr:
        diag_parts.append(stderr)
    if isinstance(parsed, dict):
        for key in ("error", "code", "message", "summary", "details", "reason"):
            val = parsed.get(key)
            if val:
                diag_parts.append(str(val))
        errors_list = parsed.get("errors")
        if isinstance(errors_list, list):
            diag_parts.extend(str(item) for item in errors_list if item)
    elif stdout:
        diag_parts.append(stdout)

    haystack = "\n".join(diag_parts).lower()
    if not haystack or any(marker in haystack for marker in PERMANENT_SSH_MARKERS):
        return False
    return any(marker in haystack for marker in TRANSIENT_SSH_MARKERS)


def summarize_transient_error(stdout: str, stderr: str, parsed: Any | None) -> str:
    if isinstance(parsed, dict):
        for key in ("error", "summary", "message"):
            if parsed.get(key):
                return str(parsed[key]).splitlines()[0][:200]
        errors_list = parsed.get("errors")
        if isinstance(errors_list, list) and errors_list:
            return str(errors_list[0]).splitlines()[0][:200]
    for blob in (stderr, stdout):
        first = next((line.strip() for line in blob.splitlines() if line.strip()), "")
        if first:
            return first[:200]
    return "transient SSH disconnect"


def run_cli(
    cmd: list[str],
    step: str,
    timeout_secs: int,
    dry_run: bool = False,
    max_retries: int = DEFAULT_MAX_RETRIES,
    backoff_base_secs: float = DEFAULT_RETRY_BACKOFF_SECS,
    sleep_fn: Callable[[float], None] = time.sleep,
) -> tuple[int, str, str, Any | None]:
    if dry_run:
        print(f"[DRY-RUN] [{step}] {format_command(cmd)}")
        return 0, "", "", {}

    retries = max(0, max_retries)
    for attempt in range(retries + 1):
        try:
            proc = subprocess.run(cmd, text=True, capture_output=True, timeout=timeout_secs, check=False)
        except subprocess.TimeoutExpired as exc:
            raise RemoteStepError(
                step=step,
                exit_code=124,
                message=f"Command timed out after {timeout_secs}s",
                details=f"cmd: {format_command(cmd)}\nstdout:\n{exc.stdout or ''}\nstderr:\n{exc.stderr or ''}",
            ) from exc

        parsed = try_parse_json(proc.stdout)
        if attempt < retries and is_transient_ssh_error(proc.returncode, proc.stdout, proc.stderr, parsed):
            delay = backoff_base_secs * (2 ** attempt)
            reason = summarize_transient_error(proc.stdout, proc.stderr, parsed)
            print(
                f"[WARN] [{step}] transient SSH error (retry {attempt + 1}/{retries} in {delay:.1f}s): {reason}",
                file=sys.stderr,
            )
            sleep_fn(delay)
            continue
        return proc.returncode, proc.stdout, proc.stderr, parsed

    raise AssertionError("unreachable")


def extract_exec_details(stdout: str, stderr: str, parsed: Any | None) -> str:
    parts: list[str] = []
    if isinstance(parsed, dict):
        if parsed.get("error"):
            parts.append(f"error: {parsed['error']}")
        errors_list = parsed.get("errors")
        if isinstance(errors_list, list) and errors_list:
            parts.append("errors:\n" + "\n".join(str(x) for x in errors_list[-10:]))
        if parsed.get("summary"):
            parts.append(f"summary: {parsed['summary']}")
        lines = parsed.get("lines")
        if isinstance(lines, list) and lines:
            parts.append("remote output:\n" + "\n".join(str(x) for x in lines[-80:]))
    elif stdout.strip():
        parts.append("stdout:\n" + stdout.strip()[-4000:])
    if stderr.strip():
        parts.append("stderr:\n" + stderr.strip()[-2000:])
    return "\n".join(parts)


def resolve_remote_workspace_root(
    cli: Path,
    host: str,
    workspace: str,
    timeout_secs: int,
    dry_run: bool,
    max_retries: int = DEFAULT_MAX_RETRIES,
) -> str:
    if dry_run:
        return f"<workspace:{workspace}>"

    rc, stdout, stderr, parsed = run_cli(
        [str(cli), "host", "list", "--json"],
        step="host-list",
        timeout_secs=timeout_secs,
        dry_run=False,
        max_retries=max_retries,
    )
    if rc != 0 or not isinstance(parsed, list):
        raise RemoteStepError(
            step="host-list",
            exit_code=rc or 1,
            message=f"Failed to query Portico host list for '{host}'",
            details=extract_exec_details(stdout, stderr, parsed),
        )

    for entry in parsed:
        if not isinstance(entry, dict):
            continue
        if entry.get("name") == host or entry.get("alias") == host:
            workspaces = (entry.get("profile") or {}).get("workspaces") or []
            for ws in workspaces:
                if isinstance(ws, dict) and ws.get("name") == workspace and ws.get("root"):
                    return str(ws["root"]).rstrip("\\/")
            raise RemoteStepError(
                step="host-list",
                exit_code=2,
                message=f"Workspace '{workspace}' is not registered on host '{host}'.",
            )

    raise RemoteStepError(
        step="host-list",
        exit_code=2,
        message=f"Host '{host}' was not found in Portico host list.",
    )


def run_remote_exec(
    cli: Path,
    host: str,
    workspace: str,
    remote_cmd: str,
    step: str,
    timeout_secs: int,
    dry_run: bool,
    max_retries: int = DEFAULT_MAX_RETRIES,
) -> Any | None:
    cmd = [
        str(cli), "exec", host,
        "--workspace", workspace,
        "--propagate-exit-code", "--raw",
        "--sample-secs", str(timeout_secs),
        "--json", "--", remote_cmd,
    ]
    print(f"[STEP] {step}: {remote_cmd}")
    rc, stdout, stderr, parsed = run_cli(
        cmd, step=step, timeout_secs=timeout_secs + 30, dry_run=dry_run, max_retries=max_retries
    )
    if dry_run:
        return parsed

    remote_exit = parsed.get("exit_code") if isinstance(parsed, dict) else None
    status = parsed.get("status") if isinstance(parsed, dict) else None
    failed = rc != 0 or (remote_exit is not None and remote_exit != 0) or status not in (None, "ok")
    if failed:
        exit_code = int(remote_exit) if isinstance(remote_exit, int) and remote_exit != 0 else (rc or 1)
        raise RemoteStepError(
            step=step,
            exit_code=exit_code,
            message=f"Remote step '{step}' failed (rc={rc}, remote_exit={remote_exit}, status={status}).",
            details=extract_exec_details(stdout, stderr, parsed),
        )

    if isinstance(parsed, dict):
        if parsed.get("summary"):
            print(f"       {parsed['summary']}")
        lines = parsed.get("lines")
        if isinstance(lines, list) and lines:
            for line in lines[-12:]:
                print(f"       | {line}")
    return parsed


def fetch_qa_error_log(
    cli: Path, host: str, workspace: str, remote_qa_dir: str, timeout_secs: int, max_retries: int = DEFAULT_MAX_RETRIES
) -> str:
    rc, stdout, _, parsed = run_cli(
        [str(cli), "fs-read", host, f"{remote_qa_dir}/qa-error.log", "--workspace", workspace, "--json"],
        step="qa-error-log",
        timeout_secs=min(timeout_secs, 30),
        dry_run=False,
        max_retries=max_retries,
    )
    if rc == 0 and isinstance(parsed, dict) and parsed.get("lines"):
        return "\n".join(str(x) for x in parsed["lines"])
    return stdout.strip()


def discover_remote_pngs(
    cli: Path, host: str, workspace: str, remote_qa_dir: str, timeout_secs: int, max_retries: int = DEFAULT_MAX_RETRIES
) -> list[str]:
    rc, stdout, stderr, parsed = run_cli(
        [str(cli), "fs-list", host, remote_qa_dir, "--workspace", workspace, "--json"],
        step="list-qa-pngs",
        timeout_secs=min(timeout_secs, 60),
        dry_run=False,
        max_retries=max_retries,
    )
    if rc != 0 or not isinstance(parsed, dict):
        raise RemoteStepError(
            step="list-qa-pngs",
            exit_code=rc or 1,
            message=f"Failed to list remote QA PNG directory '{remote_qa_dir}'",
            details=extract_exec_details(stdout, stderr, parsed),
        )
    pngs: list[str] = []
    for entry in parsed.get("lines") or []:
        parts = str(entry).split("\t")
        name = parts[-1].strip() if parts else ""
        if name.lower().endswith(".png"):
            pngs.append(name)
    return sorted(pngs)


def join_sftp_path(root: str, *segments: str) -> str:
    clean_root = root.replace("\\", "/").rstrip("/")
    clean_segs = [s.replace("\\", "/").strip("/") for s in segments if s]
    return "/".join([clean_root, *clean_segs])


def parse_args(argv: Iterable[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Sync apps/windows to '主 windows', build, test, run --qa-render, and pull key PNGs."
    )
    parser.add_argument("--milestone", choices=("M1", "M2", "M3", "M4"), default="M1",
                        help="Milestone preset selecting up to 8 key Light/Dark PNGs to pull (default: M1).")
    parser.add_argument("--out", default=".qa-win-remote",
                        help="Local output directory for pulled Light/Dark PNG screenshots (default: .qa-win-remote).")
    parser.add_argument("--host", default=DEFAULT_HOST,
                        help=f"Portico remote Windows host name (default: {DEFAULT_HOST}).")
    parser.add_argument("--workspace", default=DEFAULT_WORKSPACE,
                        help=f"Portico remote workspace name (default: {DEFAULT_WORKSPACE}).")
    parser.add_argument("--remote-qa-dir", default=DEFAULT_REMOTE_QA_DIR,
                        help=f"Remote QA output directory relative to workspace root (default: {DEFAULT_REMOTE_QA_DIR}).")
    parser.add_argument("--pngs", default=None,
                        help="Comma-separated list of specific PNG filenames to pull (defaults to 8 key Light/Dark PNGs).")
    parser.add_argument("--all-pngs", action="store_true",
                        help="Pull all PNGs generated by --qa-render instead of the default 8 key PNGs.")
    parser.add_argument("--cli", default=None, help="Explicit path to portico CLI binary (overrides PORTICO_CLI).")
    parser.add_argument("--root", default=None, help="Optional repository root override.")
    parser.add_argument("--timeout", type=int, default=240, help="Timeout in seconds per remote step (default: 240).")
    parser.add_argument("--max-retries", type=int, default=DEFAULT_MAX_RETRIES,
                        help=f"Max exponential-backoff retries on transient SSH transport errors (default: {DEFAULT_MAX_RETRIES}).")
    parser.add_argument("--skip-sync", action="store_true", help="Skip syncing apps/windows.")
    parser.add_argument("--skip-tests", action="store_true", help="Skip Portico.Windows.Tests.exe.")
    parser.add_argument("--skip-render", action="store_true", help="Skip Portico.exe --qa-render and PNG download.")
    parser.add_argument("--full-e2e", action="store_true", help="Also run cargo test --workspace and e2e_self_test.ps1.")
    parser.add_argument("--install", action="store_true", help="Also run apps/windows/scripts/install.ps1 on remote host.")
    parser.add_argument("--dry-run", action="store_true", help="Print planned Portico CLI commands without executing.")
    return parser.parse_args(list(argv))


def main(argv: Iterable[str] | None = None) -> int:
    args = parse_args(sys.argv[1:] if argv is None else argv)

    try:
        cli = resolve_portico_cli(args.cli)
        repo_root = find_repo_root(args.root)
        out_dir = Path(args.out).resolve()

        print(f"[INFO] PORTICO_CLI={cli}")
        print(f"[INFO] repo_root={repo_root}")
        print(f"[INFO] target={args.host} workspace={args.workspace} out={out_dir}")

        remote_root = resolve_remote_workspace_root(
            cli, args.host, args.workspace, min(args.timeout, 60), args.dry_run, max_retries=args.max_retries
        )

        # 1. Sync apps/windows -> remote workspace portico-windows
        if not args.skip_sync:
            sync_cmd = [
                str(cli), "sync", args.host, str(repo_root),
                "--workspace", args.workspace, "--path", "apps/windows",
                "--exclude", "bin", "--exclude", "obj", "--exclude", ".vs", "--exclude", "*.user", "--json",
            ]
            print("[STEP] sync: syncing apps/windows to remote workspace...")
            rc, stdout, stderr, parsed = run_cli(
                sync_cmd, step="sync", timeout_secs=args.timeout, dry_run=args.dry_run, max_retries=args.max_retries
            )
            if not args.dry_run:
                if rc != 0:
                    raise RemoteStepError(
                        step="sync", exit_code=rc, message="portico sync failed.",
                        details=extract_exec_details(stdout, stderr, parsed),
                    )
                if isinstance(parsed, dict):
                    if parsed.get("remote_dir"):
                        remote_root = str(parsed["remote_dir"]).rstrip("\\/")
                    print(
                        f"       synced files={parsed.get('files_synced')} "
                        f"bytes={parsed.get('archive_bytes')} duration_ms={parsed.get('duration_ms')}"
                    )

        # 2. Remote Release build
        run_remote_exec(
            cli, args.host, args.workspace,
            r"dotnet build apps\windows\Portico.Windows.sln -c Release --nologo",
            step="dotnet-build", timeout_secs=args.timeout, dry_run=args.dry_run, max_retries=args.max_retries,
        )

        # 3. Remote Portico.Windows.Tests
        if not args.skip_tests:
            run_remote_exec(
                cli, args.host, args.workspace,
                r".\apps\windows\tests\Portico.Windows.Tests\bin\Release\net10.0-windows\Portico.Windows.Tests.exe",
                step="windows-tests", timeout_secs=args.timeout, dry_run=args.dry_run, max_retries=args.max_retries,
            )

        # 4. Remote Portico.exe --qa-render (WinExe MUST be awaited synchronously via Start-Process -Wait)
        if not args.skip_render:
            remote_qa_dir = args.remote_qa_dir
            try:
                run_remote_exec(
                    cli, args.host, args.workspace,
                    (
                        f"if (Test-Path '{remote_qa_dir}') {{ Remove-Item -Recurse -Force '{remote_qa_dir}' }}; "
                        "$p = Start-Process -FilePath '.\\apps\\windows\\src\\Portico.Windows\\bin\\Release\\net10.0-windows\\Portico.exe' "
                        f"-ArgumentList @('--qa-render', '{remote_qa_dir}') -NoNewWindow -PassThru -Wait; "
                        "exit $p.ExitCode"
                    ),
                    step="qa-render", timeout_secs=args.timeout, dry_run=args.dry_run, max_retries=args.max_retries,
                )
            except RemoteStepError as exc:
                qa_err = fetch_qa_error_log(
                    cli, args.host, args.workspace, remote_qa_dir, args.timeout, max_retries=args.max_retries
                )
                if qa_err:
                    exc.details = f"{exc.details}\nqa-error.log:\n{qa_err}".strip()
                raise

            # 5. Pull back key 6-8 Light/Dark PNGs
            if args.pngs:
                selected_pngs = [p.strip() for p in args.pngs.split(",") if p.strip()]
            elif args.all_pngs and not args.dry_run:
                selected_pngs = discover_remote_pngs(
                    cli, args.host, args.workspace, remote_qa_dir, args.timeout, max_retries=args.max_retries
                )
            else:
                selected_pngs = list(MILESTONE_PNGS.get(args.milestone, DEFAULT_KEY_PNGS))

            if not selected_pngs:
                raise RemoteStepError(step="pull-pngs", exit_code=1,
                                      message="No PNG screenshots selected to pull from remote QA directory.")
            if not args.dry_run:
                out_dir.mkdir(parents=True, exist_ok=True)

            print(f"[STEP] pull-pngs: pulling {len(selected_pngs)} PNG(s) into {out_dir}")
            pulled: list[tuple[str, int]] = []
            for png in selected_pngs:
                remote_png_path = join_sftp_path(remote_root, remote_qa_dir, png)
                local_file = out_dir / png
                cp_cmd = [
                    str(cli), "cp", f"{args.host}:{remote_png_path}", str(local_file),
                    "--conflict", "overwrite", "--json",
                ]
                rc, stdout, stderr, parsed = run_cli(
                    cp_cmd, step=f"pull:{png}", timeout_secs=min(args.timeout, 120),
                    dry_run=args.dry_run, max_retries=args.max_retries,
                )
                if args.dry_run:
                    continue
                if rc != 0:
                    raise RemoteStepError(
                        step=f"pull:{png}", exit_code=rc,
                        message=f"Failed to download {png} from {args.host}:{remote_png_path}",
                        details=extract_exec_details(stdout, stderr, parsed),
                    )
                if not local_file.is_file() or local_file.stat().st_size == 0:
                    raise RemoteStepError(
                        step=f"pull:{png}", exit_code=1, message=f"Downloaded PNG missing or empty: {local_file}"
                    )
                pulled.append((png, local_file.stat().st_size))

            if not args.dry_run:
                for png, size in pulled:
                    print(f"       [OK] {png} ({size:,} bytes)")

        if args.full_e2e:
            run_remote_exec(
                cli, args.host, args.workspace,
                r"$env:Path = \"$env:USERPROFILE\.cargo\bin;\" + $env:Path; cargo test --workspace",
                step="cargo-test", timeout_secs=max(args.timeout, 360), dry_run=args.dry_run, max_retries=args.max_retries,
            )
            run_remote_exec(
                cli, args.host, args.workspace, r".\apps\windows\scripts\e2e_self_test.ps1",
                step="e2e-self-test", timeout_secs=args.timeout, dry_run=args.dry_run, max_retries=args.max_retries,
            )

        if args.install:
            run_remote_exec(
                cli, args.host, args.workspace,
                r"$env:Path = \"$env:USERPROFILE\.cargo\bin;\" + $env:Path; .\apps\windows\scripts\install.ps1",
                step="install", timeout_secs=max(args.timeout, 360), dry_run=args.dry_run, max_retries=args.max_retries,
            )

        print("[PASS] Remote Windows verification completed successfully.")
        return 0

    except RemoteStepError as exc:
        print(f"\n[ERROR] Step '{exc.step}' failed (exit {exc.exit_code}): {exc}", file=sys.stderr)
        if exc.details:
            print(exc.details, file=sys.stderr)
        return exc.exit_code
    except Exception as exc:
        print(f"\n[ERROR] Unexpected failure in verify_win_remote.py: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
