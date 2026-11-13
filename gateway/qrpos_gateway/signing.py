"""Request signature for the terminal endpoints. Must match QrPos.Core.RequestSignature."""
from __future__ import annotations

import hashlib
import hmac


def sign(secret: str, timestamp: str, method: str, path_and_query: str, body: bytes = b"") -> str:
    message = f"{timestamp}.{method.upper()}.{path_and_query}.".encode("utf-8") + body
    return "sha256=" + hmac.new(secret.encode("utf-8"), message, hashlib.sha256).hexdigest()
