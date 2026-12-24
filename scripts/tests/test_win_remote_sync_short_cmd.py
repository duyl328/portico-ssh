#!/usr/bin/env python3
"""Regression tests for M4-GAP-2-1 short single-line PowerShell orphan pruning."""

from __future__ import annotations

import os
import sys
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from scripts import verify_win_remote, win_remote_sync  # noqa: E402


class WinRemoteSyncShortCommandTests(unittest.TestCase):
    def test_remote_list_command_is_single_line_and_under_500_chars(self) -> None:
        cmd = win_remote_sync.build_remote_list_command()
        self.assertNotIn("\n", cmd)
        self.assertNotIn("\r", cmd)
        self.assertLess(len(cmd), 500)
        self.assertNotIn('\\"', cmd)
        self.assertNotIn('"', cmd)
        self.assertIn("apps\\windows\\src", cmd)
        self.assertIn("apps\\windows\\tests", cmd)
        self.assertIn("bin|obj", cmd)

    def test_200_plus_orphans_chunked_single_line_under_2000_chars(self) -> None:
        orphans = [
            f"apps/windows/src/Portico.Windows/Views/LegacyOrphanView_{i:03d}.xaml.cs"
            for i in range(215)
        ]
        orphans.append("apps/windows/src/Portico.Windows/Controls/MetricRingControl.cs")

        chunks = win_remote_sync.build_orphan_delete_chunks(orphans)
        self.assertGreater(len(chunks), 1)
        joined = "\n".join(chunks)
        self.assertIn("MetricRingControl.cs", joined)
        for chunk in chunks:
            self.assertNotIn("\n", chunk)
            self.assertNotIn("\r", chunk)
            self.assertLess(len(chunk), 2000)
            self.assertNotIn('\\"', chunk)
            self.assertNotIn('"', chunk)
            self.assertIn("Remove-Item -LiteralPath $_ -Force", chunk)

        for i in range(215):
            self.assertIn(f"LegacyOrphanView_{i:03d}.xaml.cs", joined)

    def test_compute_orphans_deletes_metric_ring_and_never_touches_bin_obj_or_escape(self) -> None:
        local_manifest = [
            "apps/windows/src/Portico.Windows/App.xaml",
            "apps/windows/src/Portico.Windows/Controls/HostTierBadgeFactory.cs",
            "apps/windows/tests/Portico.Windows.Tests/Program.cs",
        ]
        remote_lines = [
            "apps/windows/src/Portico.Windows/app.xaml",
            "apps/windows/src/Portico.Windows/Controls/HostTierBadgeFactory.cs",
            "apps/windows/src/Portico.Windows/Controls/MetricRingControl.cs",
            "apps/windows/src/Portico.Windows/bin/Release/net10.0-windows/Drop.cs",
            "apps/windows/src/Portico.Windows/obj/Release/net10.0-windows/App.g.cs",
            "apps/windows/tests/Portico.Windows.Tests/OBJ/Debug/Generated.xaml",
            "apps/windows/scripts/NotManaged.cs",
            "apps/windows/src/../escape.cs",
            "/etc/passwd.cs",
            "C:/Windows/System32/evil.cs",
        ]
        orphans = win_remote_sync.compute_orphan_paths(remote_lines, local_manifest)
        self.assertEqual(orphans, ["apps/windows/src/Portico.Windows/Controls/MetricRingControl.cs"])

    def test_unsafe_or_empty_manifest_rejected(self) -> None:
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
                    win_remote_sync.compute_orphan_paths([], bad)

    def test_zero_orphans_skips_remote_delete_step(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            src = repo / "apps/windows/src/Portico.Windows/App.xaml"
            src.parent.mkdir(parents=True, exist_ok=True)
            src.write_text("<Application/>\n", encoding="utf-8")
            cli = Path(tmp) / "portico"
            cli.write_text("#!/bin/sh\nexit 0\n", encoding="utf-8")
            os.chmod(cli, 0o755)

            steps: list[str] = []

            def fake_run_cli(cmd: list[str], step: str, **kwargs: object):
                steps.append(step)
                return 0, "", "", {"remote_dir": r"C:\ws", "files_synced": 1, "archive_bytes": 128, "duration_ms": 10}

            def fake_run_exec(_cli: Path, _host: str, _ws: str, remote_cmd: str, step: str, **kwargs: object):
                steps.append(step)
                self.assertNotIn("\n", remote_cmd)
                self.assertLess(len(remote_cmd), 500)
                return {"status": "ok", "exit_code": 0, "lines": ["apps/windows/src/Portico.Windows/App.xaml"]}

            win_remote_sync.sync_and_prune_windows(
                cli=cli,
                host="主 windows",
                workspace="portico-windows",
                repo_root=repo,
                remote_root=r"C:\ws",
                timeout_secs=30,
                dry_run=False,
                max_retries=1,
                run_cli_fn=fake_run_cli,
                run_remote_exec_fn=fake_run_exec,
                error_cls=verify_win_remote.RemoteStepError,
                extract_details_fn=verify_win_remote.extract_exec_details,
            )

            self.assertEqual(steps, ["sync", "prune-orphans-list"])


if __name__ == "__main__":
    unittest.main()
