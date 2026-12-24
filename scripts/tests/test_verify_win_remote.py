#!/usr/bin/env python3
"""Regression tests for scripts/verify_win_remote.py and scripts/win_remote_sync.py."""

from __future__ import annotations

import base64
import io
import json
import os
import re
import subprocess
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parents[2]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from scripts import verify_win_remote, win_remote_sync  # noqa: E402


def _extract_manifest(prune_cmd: str) -> list[str]:
    match = re.search(r"FromBase64String\('([A-Za-z0-9+/=]+)'\)", prune_cmd)
    if not match:
        raise AssertionError("Prune command missing Base64 manifest payload")
    raw = base64.b64decode(match.group(1)).decode("utf-8")
    return [line for line in raw.split("\n") if line]


def _make_fake_repo(base: Path) -> Path:
    repo = base / "repo"
    files = [
        "apps/windows/Portico.Windows.sln",
        "apps/windows/src/Portico.Windows/App.xaml",
        "apps/windows/src/Portico.Windows/Controls/HostTierBadgeFactory.cs",
        "apps/windows/src/Portico.Windows/Controls/LegacyUpper.CS",
        "apps/windows/src/Portico.Windows/Portico.Windows.csproj",
        "apps/windows/src/Portico.Windows/bin/Release/net10.0-windows/Drop.cs",
        "apps/windows/src/Portico.Windows/obj/Release/net10.0-windows/App.g.cs",
        "apps/windows/src/Portico.Windows/OBJ/Debug/Generated.xaml",
        "apps/windows/tests/Portico.Windows.Tests/Unit.cs",
        "apps/windows/tests/Portico.Windows.Tests/bin/Debug/Out.cs",
        "apps/windows/tests/Portico.Windows.Tests/obj/Debug/Out.xaml",
        "apps/windows/scripts/helper.cs",
    ]
    for rel in files:
        path = repo / rel
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("// stub\n", encoding="utf-8")
    return repo


def _make_fake_cli(base: Path) -> Path:
    cli = base / "portico"
    cli.write_text("#!/bin/sh\nexit 0\n", encoding="utf-8")
    os.chmod(cli, 0o755)
    return cli


class WinRemoteSyncTests(unittest.TestCase):
    def test_manifest_includes_only_src_and_tests_cs_xaml_excluding_bin_obj(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = _make_fake_repo(Path(tmp))
            manifest = win_remote_sync.build_local_source_manifest(repo)
            self.assertEqual(
                manifest,
                [
                    "apps/windows/src/Portico.Windows/App.xaml",
                    "apps/windows/src/Portico.Windows/Controls/HostTierBadgeFactory.cs",
                    "apps/windows/src/Portico.Windows/Controls/LegacyUpper.CS",
                    "apps/windows/tests/Portico.Windows.Tests/Unit.cs",
                ],
            )

    def test_manifest_refuses_empty_source_tree(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            empty_repo = Path(tmp) / "empty"
            (empty_repo / "apps/windows/src").mkdir(parents=True)
            with self.assertRaises(ValueError):
                win_remote_sync.build_local_source_manifest(empty_repo)

    def test_prune_command_filters_manifest_and_guards_bin_obj_and_quotes(self) -> None:
        cmd = win_remote_sync.build_orphan_prune_command([
            "apps/windows/src/Portico.Windows/Controls/HostTierBadgeFactory.cs",
            "apps/windows/tests/Portico.Windows.Tests/Unit.cs",
            "apps/windows/src/Portico.Windows/obj/Release/App.g.cs",
            "apps/windows/src/Portico.Windows/BIN/Debug/Temp.xaml",
            "apps/windows/src/Portico.Windows/Portico.Windows.csproj",
            "apps/windows/scripts/NotSource.cs",
        ])
        self.assertEqual(
            _extract_manifest(cmd),
            [
                "apps/windows/src/Portico.Windows/Controls/HostTierBadgeFactory.cs",
                "apps/windows/tests/Portico.Windows.Tests/Unit.cs",
            ],
        )
        self.assertNotIn('\\"', cmd)
        self.assertNotIn('\\\\"', cmd)
        self.assertNotIn('"', cmd)
        self.assertIn("$targets = @('apps\\windows\\src', 'apps\\windows\\tests')", cmd)
        self.assertIn("if ($item.Name -ieq 'bin' -or $item.Name -ieq 'obj') { continue }", cmd)
        self.assertIn("if ($keep.Count -eq 0) { throw ", cmd)
        self.assertIn("Remove-Item -LiteralPath $item.FullName -Force", cmd)
        self.assertIn("[System.StringComparer]::OrdinalIgnoreCase", cmd)

    def test_prune_command_rejects_unsafe_and_empty_manifests(self) -> None:
        for bad in (
            [],
            ["apps/windows/src/Portico.Windows/obj/App.g.cs"],
            ["apps/windows/src/../escape.cs"],
            ["/apps/windows/src/Abs.cs"],
            ["C:/portico/apps/windows/src/Drive.cs"],
            ["apps/windows/src/Bad\nLine.cs"],
        ):
            with self.subTest(bad=bad):
                with self.assertRaises(ValueError):
                    win_remote_sync.build_orphan_prune_command(bad)

    def test_sync_and_prune_updates_remote_root_and_omits_deleted_orphan(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = _make_fake_repo(Path(tmp))
            cli = _make_fake_cli(Path(tmp))
            events: list[tuple[str, str]] = []

            def fake_run_cli(cmd: list[str], step: str, **kwargs: object):
                events.append((step, cmd[1]))
                return 0, "", "", {
                    "remote_dir": r"C:\Users\weiyp\src\portico-windows\\",
                    "files_synced": 4,
                    "archive_bytes": 1024,
                    "duration_ms": 50,
                }

            def fake_run_exec(
                _cli: Path, host: str, workspace: str, remote_cmd: str, step: str, **kwargs: object
            ):
                events.append((step, remote_cmd))
                return {"status": "ok", "exit_code": 0}

            updated_root = win_remote_sync.sync_and_prune_windows(
                cli=cli,
                host="主 windows",
                workspace="portico-windows",
                repo_root=repo,
                remote_root=r"C:\old",
                timeout_secs=60,
                dry_run=False,
                max_retries=1,
                run_cli_fn=fake_run_cli,
                run_remote_exec_fn=fake_run_exec,
                error_cls=verify_win_remote.RemoteStepError,
                extract_details_fn=verify_win_remote.extract_exec_details,
            )

            self.assertEqual(updated_root, r"C:\Users\weiyp\src\portico-windows")
            self.assertEqual([name for name, _ in events], ["sync", "prune-orphans"])
            manifest = _extract_manifest(events[1][1])
            self.assertNotIn(
                "apps/windows/src/Portico.Windows/Controls/MetricRingControl.cs",
                manifest,
            )
            self.assertNotIn(
                "apps/windows/src/Portico.Windows/obj/Release/net10.0-windows/App.g.cs",
                manifest,
            )

    def test_sync_failure_stops_before_prune(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = _make_fake_repo(Path(tmp))
            cli = _make_fake_cli(Path(tmp))
            exec_called = False

            def failing_run_cli(*args: object, **kwargs: object):
                return 1, "", "sync exploded", None

            def fake_run_exec(*args: object, **kwargs: object):
                nonlocal exec_called
                exec_called = True
                return {}

            with self.assertRaises(verify_win_remote.RemoteStepError) as ctx:
                win_remote_sync.sync_and_prune_windows(
                    cli=cli,
                    host="主 windows",
                    workspace="portico-windows",
                    repo_root=repo,
                    remote_root=r"C:\old",
                    timeout_secs=60,
                    dry_run=False,
                    max_retries=0,
                    run_cli_fn=failing_run_cli,
                    run_remote_exec_fn=fake_run_exec,
                    error_cls=verify_win_remote.RemoteStepError,
                    extract_details_fn=verify_win_remote.extract_exec_details,
                )

            self.assertEqual(ctx.exception.step, "sync")
            self.assertFalse(exec_called)


class VerifyWinRemoteCliTests(unittest.TestCase):
    def _host_list_stdout(self) -> str:
        return json.dumps([
            {
                "name": "主 windows",
                "profile": {
                    "workspaces": [
                        {"name": "portico-windows", "root": r"C:\Users\weiyp\src\portico-windows"}
                    ]
                },
            }
        ])

    def test_main_sync_prunes_before_build_and_uses_valid_ps_paths(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = _make_fake_repo(Path(tmp))
            cli = _make_fake_cli(Path(tmp))
            captured: list[list[str]] = []

            def fake_subprocess(cmd: list[str], **kwargs: object):
                captured.append(list(cmd))
                if cmd[1] == "host":
                    return subprocess.CompletedProcess(cmd, 0, self._host_list_stdout(), "")
                if cmd[1] == "sync":
                    return subprocess.CompletedProcess(
                        cmd, 0,
                        json.dumps({"remote_dir": r"C:\Users\weiyp\src\portico-windows", "files_synced": 4}),
                        "",
                    )
                return subprocess.CompletedProcess(
                    cmd, 0, json.dumps({"status": "ok", "exit_code": 0, "lines": []}), ""
                )

            buf = io.StringIO()
            with mock.patch.object(verify_win_remote.subprocess, "run", side_effect=fake_subprocess):
                with redirect_stdout(buf):
                    rc = verify_win_remote.main([
                        "--cli", str(cli),
                        "--root", str(repo),
                        "--milestone", "M4",
                        "--skip-tests",
                        "--skip-render",
                        "--full-e2e",
                        "--install",
                    ])

            self.assertEqual(rc, 0)
            remote_cmds = [cmd[-1] for cmd in captured if cmd[1] == "exec"]
            self.assertEqual(len(remote_cmds), 5)
            # 0: prune-orphans, 1: dotnet-build, 2: cargo-test, 3: e2e-self-test, 4: install
            prune_cmd, build_cmd, cargo_cmd, e2e_cmd, install_cmd = remote_cmds
            self.assertIn("FromBase64String", prune_cmd)
            self.assertIn("dotnet build", build_cmd)
            self.assertEqual(
                cargo_cmd,
                "$env:Path = $env:USERPROFILE + '\\.cargo\\bin;' + $env:Path; cargo test --workspace",
            )
            self.assertEqual(e2e_cmd, r".\apps\windows\scripts\e2e_self_test.ps1")
            self.assertEqual(
                install_cmd,
                "$env:Path = $env:USERPROFILE + '\\.cargo\\bin;' + $env:Path; .\\apps\\windows\\scripts\\install.ps1",
            )
            for cmd_str in remote_cmds:
                self.assertNotIn('\\"', cmd_str)
                self.assertNotIn('\\\\"', cmd_str)

    def test_dry_run_full_e2e_and_install_emit_no_illegal_escaped_quotes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = _make_fake_repo(Path(tmp))
            cli = _make_fake_cli(Path(tmp))
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = verify_win_remote.main([
                    "--cli", str(cli),
                    "--root", str(repo),
                    "--milestone", "M4",
                    "--full-e2e",
                    "--install",
                    "--dry-run",
                ])

            output = buf.getvalue()
            self.assertEqual(rc, 0)
            self.assertIn("[DRY-RUN] [prune-orphans]", output)
            self.assertIn(
                "$env:Path = $env:USERPROFILE + '\\.cargo\\bin;' + $env:Path; cargo test --workspace",
                output,
            )
            self.assertIn(
                "$env:Path = $env:USERPROFILE + '\\.cargo\\bin;' + $env:Path; .\\apps\\windows\\scripts\\install.ps1",
                output,
            )
            self.assertNotIn('\\"', output)
            self.assertNotIn('\\\\"', output)

    def test_run_cli_retries_transient_ssh_errors_with_exponential_backoff(self) -> None:
        responses = [
            subprocess.CompletedProcess(["portico"], 1, "", "ssh_error: connection reset by peer (os error 54)"),
            subprocess.CompletedProcess(["portico"], 1, json.dumps({"status": "error", "error": "broken pipe"}), ""),
            subprocess.CompletedProcess(["portico"], 0, json.dumps({"status": "ok", "exit_code": 0}), ""),
        ]
        sleeps: list[float] = []
        with mock.patch.object(verify_win_remote.subprocess, "run", side_effect=responses) as mocked:
            rc, _out, _err, parsed = verify_win_remote.run_cli(
                ["portico", "exec"],
                step="dotnet-build",
                timeout_secs=30,
                max_retries=3,
                backoff_base_secs=2.0,
                sleep_fn=sleeps.append,
            )

        self.assertEqual(rc, 0)
        self.assertEqual(parsed, {"status": "ok", "exit_code": 0})
        self.assertEqual(mocked.call_count, 3)
        self.assertEqual(sleeps, [2.0, 4.0])

    def test_run_cli_never_retries_real_nonzero_exit_or_permanent_errors(self) -> None:
        cases = [
            (
                "remote-nonzero-with-reset-text",
                subprocess.CompletedProcess(
                    ["portico"], 1,
                    json.dumps({"status": "error", "exit_code": 1, "error": "connection reset by peer"}),
                    "",
                ),
            ),
            (
                "remote-build-failure",
                subprocess.CompletedProcess(
                    ["portico"], 1,
                    json.dumps({"status": "error", "exit_code": 1, "error": "CS0246 missing type"}),
                    "",
                ),
            ),
            (
                "permanent-auth-marker-overrides-transient",
                subprocess.CompletedProcess(
                    ["portico"], 1, "",
                    "ssh_error: connection reset by peer; Permission denied (publickey)",
                ),
            ),
            (
                "transient-text-only-in-remote-lines",
                subprocess.CompletedProcess(
                    ["portico"], 1,
                    json.dumps({"status": "error", "exit_code": 1, "lines": ["ssh_error: fake log line"]}),
                    "",
                ),
            ),
            (
                "rc-zero-ok-with-transient-line",
                subprocess.CompletedProcess(
                    ["portico"], 0,
                    json.dumps({"status": "ok", "exit_code": 0, "lines": ["connection reset by peer"]}),
                    "",
                ),
            ),
        ]
        for name, response in cases:
            with self.subTest(case=name):
                sleeps: list[float] = []
                with mock.patch.object(verify_win_remote.subprocess, "run", return_value=response) as mocked:
                    verify_win_remote.run_cli(
                        ["portico", "exec"],
                        step="windows-tests",
                        timeout_secs=30,
                        max_retries=3,
                        backoff_base_secs=2.0,
                        sleep_fn=sleeps.append,
                    )
                self.assertEqual(mocked.call_count, 1)
                self.assertEqual(sleeps, [])


if __name__ == "__main__":
    unittest.main()
