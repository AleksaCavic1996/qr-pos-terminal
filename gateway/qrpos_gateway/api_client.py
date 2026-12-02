"""Signed calls to the payment API on behalf of the terminal."""
from __future__ import annotations

import json
import time
from collections.abc import Callable

import httpx

from .signing import sign


class ApiUnavailable(Exception):
    """The API could not be reached or failed on its side. Worth retrying later."""


class ApiRejected(Exception):
    """The API refused the request (wrong terminal id or secret). Retrying will not help."""


class ApiClient:
    def __init__(
        self,
        base_url: str,
        terminal_id: str,
        terminal_secret: str,
        *,
        transport: httpx.BaseTransport | None = None,
        now: Callable[[], float] = time.time,
    ) -> None:
        self._client = httpx.Client(base_url=base_url, timeout=httpx.Timeout(5.0, connect=1.0), transport=transport)
        self._terminal_id = terminal_id
        self._secret = terminal_secret
        self._now = now

    def close(self) -> None:
        self._client.close()

    def get_state(self) -> dict:
        """What the terminal should show: {"serverTime": ..., "payment": {...} or None}."""
        return self._send("GET", "/api/terminal/state").json()

    def cancel(self, payment_id: str) -> bool:
        """Cancels the payment. True when it is cancelled now; False when there was nothing left
        to cancel (already paid, expired or unknown). Both mean the request is finished."""
        response = self._send("POST", f"/api/terminal/payments/{payment_id}/cancel", finished=(404, 409))
        return response.status_code == 200

    def pay_with_code(self, payment_id: str, code: str) -> str | None:
        """Pays the payment with a customer's code that the camera read. None when it is paid now;
        otherwise the API's reason, such as "invalid_code", "code_used", "code_expired" or "cancelled"."""
        response = self._send("POST", f"/api/terminal/payments/{payment_id}/pay-with-code",
                              finished=(400, 404, 409, 410), body={"code": code})
        if response.status_code == 200:
            return None
        try:
            return str(response.json().get("code") or "rejected")
        except ValueError:
            return "rejected"

    def _send(self, method: str, path: str, finished: tuple[int, ...] = (), body: dict | None = None) -> httpx.Response:
        timestamp = str(int(self._now()))
        content = json.dumps(body).encode("utf-8") if body is not None else b""
        headers = {
            "X-Terminal-Id": self._terminal_id,
            "X-Timestamp": timestamp,
            # The signature covers the exact bytes sent, so they are serialized once, here.
            "X-Signature": sign(self._secret, timestamp, method, path, content),
        }
        if body is not None:
            headers["Content-Type"] = "application/json"
        try:
            response = self._client.request(method, path, headers=headers, content=content or None)
        except httpx.HTTPError as exc:
            raise ApiUnavailable(str(exc) or type(exc).__name__) from exc
        if response.status_code == 200 or response.status_code in finished:
            return response
        if response.status_code in (401, 403):
            raise ApiRejected(f"the API rejected the terminal credentials ({response.status_code})")
        raise ApiUnavailable(f"unexpected status {response.status_code}")
