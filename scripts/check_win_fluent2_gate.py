#!/usr/bin/env python3
"""Zero-dependency Fluent 2 static gate for Portico Windows (WPF + WPF-UI 4.3.0).

Checks:
  1. NO_HEX_COLOR: Hardcoded #RRGGBB / #AARRGGBB colors outside Themes/.
  2. INVALID_FONT_SIZE: Bare numeric FontSize outside the locked 5-level Fluent 2
     Type Ramp {12, 14, 16, 20}, excluding SymbolIcon/FontIcon sizing and terminal
     canvas font sizes.
  3. NO_STUB_MARKER: Any deferred task/fix comment marker or unimplemented exception stub.
  4. NO_DEPRECATED_LEGACY_UI: Removed MetricRingControl, legacy SegmentedPillBorder /
     SegmentedButton aliases, or deprecated Ring*Brush keys anywhere (including Themes/).
  5. NO_INFOBAR_CONTENT: Putting interactive children inside <ui:InfoBar.Content>
     (silently dropped by WPF-UI 4.3.0 InfoBar template; use 2-column Grid P-002 layout).
  6. FILE_TOO_LARGE: Source files under Views/Dialogs/Controls/Themes exceeding 600 lines.

Modes:
  --changed   Inspect added lines relative to git merge-base (+ untracked files)
              under apps/windows/src/Portico.Windows/.
  --all       Full-file scan across apps/windows/src/Portico.Windows/Views,
              Dialogs, Controls, and Themes.
"""

from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Iterable

ALLOWED_FONT_SIZES = {12.0, 14.0, 16.0, 20.0}
MAX_SOURCE_LINES = 600
LINE_LIMIT_SUBDIRS = {"Views", "Dialogs", "Controls", "Themes"}
SUPPORTED_EXTENSIONS = {".xaml", ".cs"}
SKIP_DIR_NAMES = {"bin", "obj", ".vs", "Assets"}
WIN_SRC_REL = Path("apps/windows/src/Portico.Windows")
ALL_SCAN_SUBDIRS = ("Views", "Dialogs", "Controls", "Themes")

HEX_COLOR_RE = re.compile(r"(?<![0-9A-Fa-f])#(?:[0-9A-Fa-f]{8}|[0-9A-Fa-f]{6})(?![0-9A-Fa-f])")
DEPRECATED_LEGACY_UI_RE = re.compile(
    r"(?<![A-Za-z0-9_])(?:"
    r"MetricRingControl|"
    r"SegmentedPillBorder|SegmentedButton|"
    r"Ring(?:Normal|Warn|Danger|DualInner|DualOuter|Track|EmptyDash)(?:Text)?Brush"
    r")(?![A-Za-z0-9_])"
)
INFOBAR_CONTENT_RE = re.compile(r"<\s*(?:[A-Za-z0-9_]+:)?InfoBar\.Content\b")
_STUB_COMMENT_TOKENS = ("TO" + "DO", "FIX" + "ME")
_UNIMPL_EXCEPTION_TOKEN = "Not" + "ImplementedException"
STUB_COMMENT_RE = re.compile(
    r"(?<![A-Za-z0-9_])(?:" + "|".join(_STUB_COMMENT_TOKENS) + r")(?![A-Za-z0-9_])"
)
UNIMPL_EXCEPTION_RE = re.compile(r"\b" + _UNIMPL_EXCEPTION_TOKEN + r"\b")

XAML_FONT_SIZE_RE = re.compile(r'\bFontSize\s*=\s*"(\d+(?:\.\d+)?)"')
XAML_SETTER_FONT_SIZE_RE = re.compile(
    r'Property\s*=\s*"FontSize"[^>]*\bValue\s*=\s*"(\d+(?:\.\d+)?)"'
    r'|Value\s*=\s*"(\d+(?:\.\d+)?)"[^>]*\bProperty\s*=\s*"FontSize"'
)
CS_FONT_SIZE_RE = re.compile(r'(?<![A-Za-z0-9_])FontSize\s*=\s*(\d+(?:\.\d+)?)\s*[dfmDFM]?')

ICON_TAG_RE = re.compile(r"<\s*(?:[A-Za-z0-9_]+:)?(?:SymbolIcon|FontIcon)\b")
ICON_CS_HINT_RE = re.compile(r"\b(?:SymbolIcon|FontIcon|CrispIcon)\b|icon\w*\.FontSize", re.IGNORECASE)
TERMINAL_CANVAS_HINT_RE = re.compile(
    r"\b(?:TerminalFontSize|OutputBox|SplitOutputBox|TerminalOutput|TerminalCanvas|"
    r"TerminalPalettes|TerminalBridge|BuildThemeMessage|xterm)\b",
    re.IGNORECASE,
)

HUNK_HEADER_RE = re.compile(r"^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@")
XAML_START_TAG_RE = re.compile(r"<\s*([A-Za-z0-9_:-]+)\b")


@dataclass(frozen=True)
class Violation:
    rule: str
    path: str
    line: int
    message: str
    snippet: str


def find_repo_root(explicit_root: str | None) -> Path:
    if explicit_root:
        return Path(explicit_root).resolve()
    return Path(__file__).resolve().parent.parent


def is_in_themes(rel_path: str) -> bool:
    parts = Path(rel_path).parts
    return "Themes" in parts


def is_line_limit_checked(rel_path: str) -> bool:
    try:
        rel = Path(rel_path).relative_to(WIN_SRC_REL)
    except ValueError:
        return False
    return bool(rel.parts) and rel.parts[0] in LINE_LIMIT_SUBDIRS


def is_supported_win_source(rel_path: str) -> bool:
    p = Path(rel_path)
    if p.suffix.lower() not in SUPPORTED_EXTENSIONS:
        return False
    if any(part in SKIP_DIR_NAMES for part in p.parts):
        return False
    try:
        p.relative_to(WIN_SRC_REL)
        return True
    except ValueError:
        return False


def run_git(repo_root: Path, args: list[str]) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        ["git", *args],
        cwd=str(repo_root),
        text=True,
        capture_output=True,
        check=False,
    )


def resolve_merge_base(repo_root: Path, explicit_base: str | None) -> str:
    if explicit_base:
        mb = run_git(repo_root, ["merge-base", "HEAD", explicit_base])
        if mb.returncode == 0 and mb.stdout.strip():
            return mb.stdout.strip()
        return explicit_base

    for candidate in ("main", "master", "origin/main", "origin/master"):
        verify = run_git(repo_root, ["rev-parse", "--verify", "--quiet", candidate])
        if verify.returncode != 0:
            continue
        mb = run_git(repo_root, ["merge-base", "HEAD", candidate])
        if mb.returncode == 0 and mb.stdout.strip():
            return mb.stdout.strip()

    head_parent = run_git(repo_root, ["rev-parse", "--verify", "--quiet", "HEAD~1"])
    if head_parent.returncode == 0 and head_parent.stdout.strip():
        return head_parent.stdout.strip()
    return "HEAD"


def collect_changed_lines(repo_root: Path, base_ref: str) -> dict[str, set[int]]:
    """Return mapping of repo-relative path -> set of 1-based added line numbers."""
    changed: dict[str, set[int]] = {}

    diff_proc = run_git(
        repo_root,
        ["diff", "-U0", "--no-color", base_ref, "--", str(WIN_SRC_REL)],
    )
    if diff_proc.returncode != 0:
        raise RuntimeError(f"git diff failed against {base_ref}: {diff_proc.stderr.strip()}")

    current_file: str | None = None
    current_line = 0
    for raw in diff_proc.stdout.splitlines():
        if raw.startswith("+++ b/"):
            candidate = raw[6:]
            current_file = candidate if is_supported_win_source(candidate) else None
            continue
        if raw.startswith("--- ") or raw.startswith("diff --git "):
            if raw.startswith("diff --git "):
                current_file = None
            continue
        if current_file is None:
            continue
        m = HUNK_HEADER_RE.match(raw)
        if m:
            current_line = int(m.group(1))
            continue
        if raw.startswith("+") and not raw.startswith("+++"):
            changed.setdefault(current_file, set()).add(current_line)
            current_line += 1
        elif not raw.startswith("-"):
            current_line += 1

    untracked_proc = run_git(
        repo_root,
        ["ls-files", "--others", "--exclude-standard", "--", str(WIN_SRC_REL)],
    )
    if untracked_proc.returncode == 0:
        for rel in untracked_proc.stdout.splitlines():
            rel = rel.strip()
            if not rel or not is_supported_win_source(rel):
                continue
            full_path = repo_root / rel
            if full_path.is_file():
                line_count = len(full_path.read_text(encoding="utf-8", errors="replace").splitlines())
                changed[rel] = set(range(1, line_count + 1))

    return changed


def collect_all_target_files(repo_root: Path) -> list[str]:
    targets: list[str] = []
    for sub in ALL_SCAN_SUBDIRS:
        base_dir = repo_root / WIN_SRC_REL / sub
        if not base_dir.is_dir():
            continue
        for file_path in sorted(base_dir.rglob("*")):
            if not file_path.is_file():
                continue
            rel = file_path.relative_to(repo_root).as_posix()
            if is_supported_win_source(rel):
                targets.append(rel)
    return targets


def build_xaml_tag_context(lines: list[str]) -> list[str]:
    """For each 1-based line (stored at index i-1), return the enclosing XAML open-tag text."""
    contexts: list[str] = []
    open_tag_buf = ""
    in_tag = False
    in_comment = False

    for line in lines:
        stripped = line.strip()
        if in_comment:
            contexts.append("")
            if "-->" in line:
                in_comment = False
            continue
        if stripped.startswith("<!--"):
            contexts.append("")
            if "-->" not in line:
                in_comment = True
            continue

        if in_tag:
            open_tag_buf += " " + stripped
            contexts.append(open_tag_buf)
            if ">" in line:
                in_tag = False
                open_tag_buf = ""
        else:
            if "<" in line and not stripped.startswith("</"):
                tag_start = line.find("<")
                segment = line[tag_start:]
                if ">" not in segment:
                    in_tag = True
                    open_tag_buf = segment.strip()
                    contexts.append(open_tag_buf)
                else:
                    contexts.append(line)
            else:
                contexts.append(line)

    return contexts


def build_cs_symbol_icon_lines(lines: list[str]) -> set[int]:
    """Identify 1-based line numbers inside `new SymbolIcon { ... }` or `new FontIcon { ... }` blocks."""
    icon_lines: set[int] = set()
    brace_depth = 0
    in_icon_init = False

    for idx, line in enumerate(lines, start=1):
        if not in_icon_init:
            if ICON_CS_HINT_RE.search(line):
                icon_lines.add(idx)
                if "{" in line:
                    brace_depth = line.count("{") - line.count("}")
                    if brace_depth > 0:
                        in_icon_init = True
                elif "new SymbolIcon" in line or "new FontIcon" in line:
                    # Handle opening brace on the following line.
                    if idx < len(lines) and "{" in lines[idx]:
                        in_icon_init = True
                        brace_depth = 0
        else:
            icon_lines.add(idx)
            brace_depth += line.count("{") - line.count("}")
            if brace_depth <= 0 and "}" in line:
                in_icon_init = False
                brace_depth = 0

    return icon_lines


def is_comment_line(line: str, suffix: str) -> bool:
    stripped = line.strip()
    if suffix == ".cs":
        return stripped.startswith("//") or stripped.startswith("/*") or stripped.startswith("*")
    if suffix == ".xaml":
        return stripped.startswith("<!--") and stripped.endswith("-->")
    return False


def strip_inline_comment(line: str, suffix: str) -> str:
    if suffix == ".cs":
        # Strip trailing // comments outside string literals (lightweight scan).
        in_str = False
        escaped = False
        for i in range(len(line) - 1):
            ch = line[i]
            if escaped:
                escaped = False
                continue
            if ch == "\\" and in_str:
                escaped = True
                continue
            if ch == '"':
                in_str = not in_str
                continue
            if not in_str and ch == "/" and line[i + 1] == "/":
                return line[:i]
        return line
    if suffix == ".xaml":
        return re.sub(r"<!--.*?-->", "", line)
    return line


def is_terminal_canvas_context(line: str, context: str, prev_lines: list[str]) -> bool:
    if TERMINAL_CANVAS_HINT_RE.search(line) or TERMINAL_CANVAS_HINT_RE.search(context):
        return True
    for prev in prev_lines:
        if TERMINAL_CANVAS_HINT_RE.search(prev):
            return True
    return False


def is_icon_micro_badge_context(rel_path: str, lines: list[str], line_no: int, val: float) -> bool:
    if val != 8.0 or Path(rel_path).parts[-2:] != ("Controls", "FileIconFactory.cs"):
        return False
    window = "\n".join(lines[max(0, line_no - 20) : line_no])
    return "CrispIcon.Create" in window and "spec.BadgeText" in window and "new TextBlock" in window


def inspect_file(
    repo_root: Path,
    rel_path: str,
    target_lines: set[int] | None,
) -> list[Violation]:
    full_path = repo_root / rel_path
    if not full_path.is_file():
        return []

    raw_text = full_path.read_text(encoding="utf-8", errors="replace")
    lines = raw_text.splitlines()
    suffix = full_path.suffix.lower()
    in_themes = is_in_themes(rel_path)

    xaml_contexts = build_xaml_tag_context(lines) if suffix == ".xaml" else []
    cs_icon_lines = build_cs_symbol_icon_lines(lines) if suffix == ".cs" else set()

    violations: list[Violation] = []
    if is_line_limit_checked(rel_path) and len(lines) > MAX_SOURCE_LINES:
        violations.append(
            Violation(
                rule="FILE_TOO_LARGE",
                path=rel_path,
                line=len(lines),
                message=f"File has {len(lines)} lines (limit <= {MAX_SOURCE_LINES})",
                snippet=f"total_lines={len(lines)}",
            )
        )

    in_xml_comment = False

    for line_no, line in enumerate(lines, start=1):
        # Track multi-line XML comments for style/color rules.
        if suffix == ".xaml":
            if in_xml_comment:
                if "-->" in line:
                    in_xml_comment = False
                line_is_xml_comment = True
            elif "<!--" in line and "-->" not in line:
                in_xml_comment = True
                line_is_xml_comment = True
            else:
                line_is_xml_comment = False
        else:
            line_is_xml_comment = False

        if target_lines is not None and line_no not in target_lines:
            continue

        snippet = line.strip()
        if len(snippet) > 140:
            snippet = snippet[:137] + "..."

        # Rule 3: Deferred placeholder comment markers and unimplemented exception stubs (checked everywhere).
        stub_match = STUB_COMMENT_RE.search(line)
        if stub_match:
            violations.append(
                Violation(
                    rule="NO_STUB_MARKER",
                    path=rel_path,
                    line=line_no,
                    message=f"Found forbidden placeholder marker ({stub_match.group(0)})",
                    snippet=snippet,
                )
            )
        if UNIMPL_EXCEPTION_RE.search(line):
            violations.append(
                Violation(
                    rule="NO_STUB_MARKER",
                    path=rel_path,
                    line=line_no,
                    message=f"Found forbidden {_UNIMPL_EXCEPTION_TOKEN} stub",
                    snippet=snippet,
                )
            )

        if line_is_xml_comment or is_comment_line(line, suffix):
            continue

        code_line = strip_inline_comment(line, suffix)

        # Rule 4: Removed legacy ring control, ring brush tokens, and deprecated segmented aliases (checked everywhere, incl. Themes/).
        legacy_match = DEPRECATED_LEGACY_UI_RE.search(code_line)
        if legacy_match:
            violations.append(
                Violation(
                    rule="NO_DEPRECATED_LEGACY_UI",
                    path=rel_path,
                    line=line_no,
                    message=f"Reference to removed legacy control/style/resource: {legacy_match.group(0)}",
                    snippet=snippet,
                )
            )

        # Rule 5: WPF-UI 4.3.0 InfoBar.Content drops interactive children (P-002).
        if suffix == ".xaml" and INFOBAR_CONTENT_RE.search(code_line):
            violations.append(
                Violation(
                    rule="NO_INFOBAR_CONTENT",
                    path=rel_path,
                    line=line_no,
                    message="Do not place children in InfoBar.Content; use 2-column Grid inside Caution/Info Border (P-002)",
                    snippet=snippet,
                )
            )

        # Rule 1: Hardcoded #RRGGBB / #AARRGGBB outside Themes/.
        if not in_themes:
            hex_matches = HEX_COLOR_RE.findall(code_line)
            if hex_matches:
                joined = ", ".join(dict.fromkeys(hex_matches))
                violations.append(
                    Violation(
                        rule="NO_HEX_COLOR",
                        path=rel_path,
                        line=line_no,
                        message=f"Hardcoded hex color outside Themes/: {joined}",
                        snippet=snippet,
                    )
                )

        # Rule 2: Bare numeric FontSize outside {12, 14, 16, 20}
        # (excluding SymbolIcon/FontIcon sizes and terminal canvas font sizes).
        if suffix == ".xaml":
            context = xaml_contexts[line_no - 1]
            is_icon_ctx = bool(ICON_TAG_RE.search(context))
            prev_window = lines[max(0, line_no - 4) : line_no - 1]
            is_term_ctx = is_terminal_canvas_context(code_line, context, prev_window)
            if not is_icon_ctx and not is_term_ctx:
                font_matches = list(XAML_FONT_SIZE_RE.finditer(code_line))
                for m in font_matches:
                    val = float(m.group(1))
                    if val not in ALLOWED_FONT_SIZES:
                        violations.append(
                            Violation(
                                rule="INVALID_FONT_SIZE",
                                path=rel_path,
                                line=line_no,
                                message=f"Bare FontSize={m.group(1)} outside Fluent 2 Type Ramp {{12, 14, 16, 20}}",
                                snippet=snippet,
                            )
                        )
                for m in XAML_SETTER_FONT_SIZE_RE.finditer(code_line):
                    raw_val = m.group(1) or m.group(2)
                    if raw_val and float(raw_val) not in ALLOWED_FONT_SIZES:
                        violations.append(
                            Violation(
                                rule="INVALID_FONT_SIZE",
                                path=rel_path,
                                line=line_no,
                                message=f"Setter FontSize={raw_val} outside Fluent 2 Type Ramp {{12, 14, 16, 20}}",
                                snippet=snippet,
                            )
                        )
        elif suffix == ".cs":
            prev_window = lines[max(0, line_no - 3) : line_no - 1]
            is_icon_ctx = line_no in cs_icon_lines or bool(ICON_CS_HINT_RE.search(code_line))
            is_term_ctx = is_terminal_canvas_context(code_line, "", prev_window)
            if not is_icon_ctx and not is_term_ctx:
                for m in CS_FONT_SIZE_RE.finditer(code_line):
                    val = float(m.group(1))
                    if val not in ALLOWED_FONT_SIZES and not is_icon_micro_badge_context(rel_path, lines, line_no, val):
                        violations.append(
                            Violation(
                                rule="INVALID_FONT_SIZE",
                                path=rel_path,
                                line=line_no,
                                message=f"Bare FontSize={m.group(1)} outside Fluent 2 Type Ramp {{12, 14, 16, 20}}",
                                snippet=snippet,
                            )
                        )

    return violations


def parse_args(argv: Iterable[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Static Fluent 2 visual/quality gate for Portico Windows.")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--changed", action="store_true", help="Check added lines vs git merge-base (+ untracked files).")
    mode.add_argument("--all", action="store_true", help="Scan Views, Dialogs, Controls, and Themes under Portico.Windows.")
    parser.add_argument("--base", default=None, help="Optional base git ref for --changed merge-base calculation.")
    parser.add_argument("--root", default=None, help="Optional repository root override.")
    parser.add_argument("--json", action="store_true", help="Emit machine-readable JSON output.")
    return parser.parse_args(list(argv))


def main(argv: Iterable[str] | None = None) -> int:
    args = parse_args(sys.argv[1:] if argv is None else argv)
    repo_root = find_repo_root(args.root)
    scan_all = bool(args.all)

    violations: list[Violation] = []
    scanned_files = 0
    scope_desc = ""

    try:
        if scan_all:
            targets = collect_all_target_files(repo_root)
            scope_desc = "all (Views + Dialogs + Controls + Themes)"
            scanned_files = len(targets)
            for rel in targets:
                violations.extend(inspect_file(repo_root, rel, target_lines=None))
        else:
            base_ref = resolve_merge_base(repo_root, args.base)
            changed_map = collect_changed_lines(repo_root, base_ref)
            scope_desc = f"changed vs {base_ref[:12]}"
            scanned_files = len(changed_map)
            for rel, added_lines in sorted(changed_map.items()):
                violations.extend(inspect_file(repo_root, rel, target_lines=added_lines))
    except Exception as exc:
        print(f"[ERROR] check_win_fluent2_gate failed: {exc}", file=sys.stderr)
        return 2

    rule_counts: dict[str, int] = {}
    for v in violations:
        rule_counts[v.rule] = rule_counts.get(v.rule, 0) + 1

    if args.json:
        payload = {
            "ok": len(violations) == 0,
            "scope": scope_desc,
            "scanned_files": scanned_files,
            "violation_count": len(violations),
            "counts_by_rule": rule_counts,
            "violations": [asdict(v) for v in violations],
        }
        print(json.dumps(payload, ensure_ascii=False, indent=2))
    else:
        if violations:
            for v in violations:
                print(f"[FAIL] {v.path}:{v.line} [{v.rule}] {v.message}")
                print(f"       {v.snippet}")
            summary = ", ".join(f"{k}={v}" for k, v in sorted(rule_counts.items()))
            print(
                f"\n[GATE FAILED] scope={scope_desc} files={scanned_files} "
                f"violations={len(violations)} ({summary})",
                file=sys.stderr,
            )
        else:
            print(
                f"[GATE PASSED] scope={scope_desc} files={scanned_files} violations=0"
            )

    return 0 if not violations else 1


if __name__ == "__main__":
    raise SystemExit(main())
