"""Linux vault device-key storage via Freedesktop Secret Service (libsecret) + 0600 fallback."""

from __future__ import annotations

import base64
import os
import secrets
from dataclasses import dataclass
from pathlib import Path

SECRET_SCHEMA_NAME = "io.portico.Portico.VaultKey"
LEGACY_KEY_FILENAME = ".device_key"


@dataclass
class KeyStorageStatus:
    backend: str  # "secret_service" | "legacy_file" | "custom_or_none"
    label: str
    has_key: bool


def _try_import_secret():
    try:
        import gi  # type: ignore[import-untyped]

        gi.require_version("Secret", "1")
        from gi.repository import Secret  # type: ignore[import-untyped]

        return Secret
    except Exception:
        return None


def _build_schema(Secret):
    return Secret.Schema.new(
        SECRET_SCHEMA_NAME,
        Secret.SchemaFlags.NONE,
        {
            "application": Secret.SchemaAttributeType.STRING,
            "data_dir": Secret.SchemaAttributeType.STRING,
        },
    )


class LinuxKeyStore:
    """Manages a 256-bit machine-bound vault unlock key on Linux.

    Prefers Freedesktop Secret Service (`libsecret`, backed by GNOME Keyring or KWallet).
    Falls back cleanly to a `0600` `.device_key` file inside `data_dir` in headless sessions.
    """

    def __init__(self, data_dir: Path) -> None:
        self.data_dir = data_dir
        self.legacy_path = data_dir / LEGACY_KEY_FILENAME

    def status(self) -> KeyStorageStatus:
        if self._load_secret_service() is not None:
            return KeyStorageStatus(
                backend="secret_service",
                label="Freedesktop Secret Service (GNOME Keyring / KWallet)",
                has_key=True,
            )
        if self.legacy_path.is_file():
            return KeyStorageStatus(
                backend="legacy_file",
                label=f"Local 0600 key file ({self.legacy_path.name})",
                has_key=True,
            )
        return KeyStorageStatus(
            backend="custom_or_none",
            label="Passphrase prompt / uninitialized",
            has_key=False,
        )

    def load_key(self) -> str | None:
        key = self._load_secret_service()
        if key:
            return key
        return self._load_legacy_file()

    def load_or_create_key(self) -> tuple[str, str]:
        """Return `(key, backend_name)` creating a fresh 256-bit key if none exists."""
        existing = self._load_secret_service()
        if existing:
            return existing, "secret_service"
        legacy = self._load_legacy_file()
        if legacy:
            return legacy, "legacy_file"

        raw = base64.b64encode(secrets.token_bytes(32)).decode("ascii")
        if self._save_secret_service(raw):
            return raw, "secret_service"
        self._save_legacy_file(raw)
        return raw, "legacy_file"

    def _load_secret_service(self) -> str | None:
        Secret = _try_import_secret()
        if Secret is None:
            return None
        try:
            schema = _build_schema(Secret)
            pw = Secret.password_lookup_sync(
                schema,
                {"application": "portico", "data_dir": str(self.data_dir)},
                None,
            )
            if pw and pw.strip():
                return pw.strip()
        except Exception:
            return None
        return None

    def _save_secret_service(self, key: str) -> bool:
        Secret = _try_import_secret()
        if Secret is None:
            return False
        try:
            schema = _build_schema(Secret)
            return bool(
                Secret.password_store_sync(
                    schema,
                    {"application": "portico", "data_dir": str(self.data_dir)},
                    Secret.COLLECTION_DEFAULT,
                    "Portico Vault Device Key",
                    key,
                    None,
                )
            )
        except Exception:
            return False

    def _load_legacy_file(self) -> str | None:
        if not self.legacy_path.is_file():
            return None
        try:
            text = self.legacy_path.read_text(encoding="utf-8").strip()
            return text or None
        except OSError:
            return None

    def _save_legacy_file(self, key: str) -> None:
        self.data_dir.mkdir(parents=True, exist_ok=True)
        fd = os.open(self.legacy_path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            handle.write(key + "\n")
