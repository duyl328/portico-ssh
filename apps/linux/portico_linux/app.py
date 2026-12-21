"""Adw.Application entrypoint, CSS provider, keyboard shortcuts, and headless QA screenshot hook."""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gdk, Gio, GLib, Graphene, Gsk, Gtk  # type: ignore[import-untyped]

from portico_linux import APP_ID
from portico_linux.daemon import DaemonClient
from portico_linux.window import PorticoMainWindow


class PorticoLinuxApp(Adw.Application):
    """Native GTK4 + Libadwaita application wrapper."""

    def __init__(
        self,
        data_dir: Path | None = None,
        socket_path: str | None = None,
        screenshot_path: str | None = None,
        initial_tab: str | None = None,
        initial_dialog: str | None = None,
        dark_mode: bool = False,
    ) -> None:
        super().__init__(
            application_id=APP_ID,
            flags=Gio.ApplicationFlags.NON_UNIQUE,
        )
        self._client = DaemonClient(data_dir=data_dir, socket_path=socket_path)
        self._screenshot_path = screenshot_path
        self._initial_tab = initial_tab
        self._initial_dialog = initial_dialog
        self._dark_mode = dark_mode
        self._window: PorticoMainWindow | None = None

    def do_startup(self) -> None:
        Adw.Application.do_startup(self)
        Gtk.Window.set_default_icon_name(APP_ID)
        if self._dark_mode:
            Adw.StyleManager.get_default().set_color_scheme(Adw.ColorScheme.FORCE_DARK)
        self._load_css()
        self._bind_accels()

    def _load_css(self) -> None:
        css_path = Path(__file__).with_name("style.css")
        if not css_path.is_file():
            return
        provider = Gtk.CssProvider()
        provider.load_from_path(str(css_path))
        display = Gdk.Display.get_default()
        if display is not None:
            Gtk.StyleContext.add_provider_for_display(
                display,
                provider,
                Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION,
            )

    def _bind_accels(self) -> None:
        self.set_accels_for_action("win.show-fleet", ["<Primary>0"])
        self.set_accels_for_action("win.quick-jump", ["<Primary>k"])
        self.set_accels_for_action("win.refresh", ["<Primary>r", "F5"])
        self.set_accels_for_action("win.add-host", ["<Primary>n"])
        self.set_accels_for_action("win.import-ssh", ["<Primary>i"])
        self.set_accels_for_action("win.open-terminal", ["<Primary>t"])
        self.set_accels_for_action("win.preferences", ["<Primary>comma"])

    def do_activate(self) -> None:
        if self._window is None:
            self._window = PorticoMainWindow(self, self._client)
        self._window.present()

        if self._initial_tab:
            GLib.timeout_add(450, self._switch_initial_tab)
        if self._initial_dialog:
            GLib.timeout_add(950, self._open_initial_dialog)
        if self._screenshot_path:
            GLib.timeout_add(2400, self._capture_and_quit)

    def _switch_initial_tab(self) -> bool:
        if self._window and self._initial_tab:
            self._window._view_stack.set_visible_child_name(self._initial_tab)
            self._window.queue_draw()
        return False

    def _open_initial_dialog(self) -> bool:
        if not self._window or not self._initial_dialog:
            return False
        d = self._initial_dialog
        if d == "vault":
            self._window.open_vault_unlock()
        elif d == "add-host":
            self._window.open_add_host()
        elif d == "quick-jump":
            self._window.open_quick_jump()
        elif d == "prefs":
            self._window.open_preferences()
        elif d == "auth":
            host = self._window._selected_host()
            if host:
                self._window.open_auth_assistant(host)
        return False

    def _capture_and_quit(self) -> bool:
        """Render the live GTK4 window to PNG via Gtk.WidgetPaintable + Gsk.CairoRenderer."""
        if not self._window or not self._screenshot_path:
            self.quit()
            return False
        try:
            paintable = Gtk.WidgetPaintable.new(self._window)
            width = max(self._window.get_width(), 1220)
            height = max(self._window.get_height(), 780)
            snapshot = Gtk.Snapshot.new()
            paintable.snapshot(snapshot, float(width), float(height))
            node = snapshot.to_node()
            if node is not None:
                renderer = Gsk.CairoRenderer.new()
                renderer.realize(None)
                rect = Graphene.Rect()
                rect.init(0, 0, float(width), float(height))
                texture = renderer.render_texture(node, rect)
                Path(self._screenshot_path).parent.mkdir(parents=True, exist_ok=True)
                texture.save_to_png(self._screenshot_path)
                renderer.unrealize()
                print(f"SCREENSHOT_SAVED:{self._screenshot_path}:{width}x{height}", flush=True)
            else:
                print("SCREENSHOT_ERROR:empty_render_node", file=sys.stderr, flush=True)
        except Exception as exc:  # noqa: BLE001
            print(f"SCREENSHOT_ERROR:{exc}", file=sys.stderr, flush=True)
        self.quit()
        return False


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="portico-linux", description="Portico GTK4 Linux App")
    parser.add_argument("--data-dir", type=Path, default=None, help="Override Portico data dir")
    parser.add_argument("--socket", type=str, default=None, help="Override porticod Unix socket")
    parser.add_argument(
        "--tab",
        type=str,
        default=None,
        choices=["fleet", "overview", "terminal", "docker", "files", "tunnels", "ai"],
        help="Initial tab to display",
    )
    parser.add_argument(
        "--dialog",
        type=str,
        default=None,
        choices=["vault", "auth", "add-host", "quick-jump", "prefs"],
        help="Open a dialog automatically (for visual QA)",
    )
    parser.add_argument(
        "--screenshot",
        type=str,
        default=None,
        help="Capture rendered GTK4 window to PNG path and exit (for visual QA)",
    )
    parser.add_argument("--dark", action="store_true", help="Force Libadwaita dark color scheme")
    args, gtk_args = parser.parse_known_args(argv)

    app = PorticoLinuxApp(
        data_dir=args.data_dir,
        socket_path=args.socket,
        screenshot_path=args.screenshot,
        initial_tab=args.tab,
        initial_dialog=args.dialog,
        dark_mode=args.dark,
    )
    return app.run([sys.argv[0], *gtk_args])


if __name__ == "__main__":
    raise SystemExit(main())
