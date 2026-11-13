"""Cancellations waiting to reach the API.

A press of the cancel button must not be lost because the network was down at that moment, or
because the gateway was restarted before it got through. The press is written to a small SQLite
file first and removed only after the API has answered.
"""
from __future__ import annotations

import sqlite3
import time
from contextlib import closing
from pathlib import Path


class Outbox:
    def __init__(self, path: Path | str) -> None:
        self._path = str(path)
        with closing(self._connect()) as db, db:
            db.execute(
                """
                CREATE TABLE IF NOT EXISTS cancellations (
                    payment_id TEXT PRIMARY KEY,
                    created_at REAL NOT NULL,
                    attempts   INTEGER NOT NULL DEFAULT 0,
                    last_error TEXT
                )
                """
            )

    def _connect(self) -> sqlite3.Connection:
        # A connection per operation: the button callback and the control loop run on different threads.
        return sqlite3.connect(self._path, timeout=5)

    def add(self, payment_id: str) -> None:
        """Pressing the button twice for the same payment queues it once."""
        with closing(self._connect()) as db, db:
            db.execute(
                "INSERT OR IGNORE INTO cancellations (payment_id, created_at) VALUES (?, ?)",
                (payment_id, time.time()),
            )

    def pending(self) -> list[str]:
        with closing(self._connect()) as db:
            return [row[0] for row in db.execute("SELECT payment_id FROM cancellations ORDER BY created_at")]

    def remove(self, payment_id: str) -> None:
        with closing(self._connect()) as db, db:
            db.execute("DELETE FROM cancellations WHERE payment_id = ?", (payment_id,))

    def record_failure(self, payment_id: str, error: str) -> None:
        with closing(self._connect()) as db, db:
            db.execute(
                "UPDATE cancellations SET attempts = attempts + 1, last_error = ? WHERE payment_id = ?",
                (error[:200], payment_id),
            )
