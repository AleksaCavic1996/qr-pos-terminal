"""Settings: environment variables first, then the repository's .env file."""
from __future__ import annotations

import os
from dataclasses import dataclass
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent.parent


def _read_env_file(path: Path) -> dict[str, str]:
    values: dict[str, str] = {}
    if path.is_file():
        for line in path.read_text(encoding="utf-8-sig").splitlines():
            line = line.strip()
            if line and not line.startswith("#") and "=" in line:
                key, _, value = line.partition("=")
                values[key.strip()] = value.strip()
    return values


@dataclass(frozen=True)
class Settings:
    serial_port: str
    api_base_url: str
    terminal_id: str
    terminal_secret: str
    outbox_path: Path
    poll_seconds: float = 1.0
    result_seconds: float = 8.0       # how long "paid / expired / cancelled" stays on the screen
    ping_seconds: float = 3.0         # keep-alive when the screen does not change
    api_failures_before_error: int = 3
    notice_seconds: float = 3.0       # how long a refused customer code is explained on the screen

    @classmethod
    def load(cls, env_file: Path | None = None) -> "Settings":
        values = {**_read_env_file(env_file or REPO_ROOT / ".env"), **os.environ}

        def need(name: str) -> str:
            value = values.get(name, "")
            if not value:
                raise SystemExit(f"{name} is not set (environment or .env)")
            return value

        return cls(
            serial_port=values.get("SERIAL_PORT", "COM4"),
            api_base_url=values.get("API_BASE_URL", "http://localhost:5080").rstrip("/"),
            terminal_id=need("TERMINAL_ID"),
            terminal_secret=need("TERMINAL_SECRET"),
            outbox_path=Path(values.get("OUTBOX_PATH", str(REPO_ROOT / "gateway" / "outbox.sqlite3"))),
        )
