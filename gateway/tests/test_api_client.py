import httpx
import pytest

from qrpos_gateway.api_client import ApiClient, ApiRejected, ApiUnavailable
from qrpos_gateway.outbox import Outbox
from qrpos_gateway.signing import sign

SECRET = "unit-test-terminal-secret-0123456789abcdef"


def test_signature_matches_the_api_implementation():
    # tests/QrPos.Tests/Unit/CoreTests.cs checks the same inputs against the same value.
    assert sign(SECRET, "1794571200", "post", "/api/terminal/payments/abc/cancel") == (
        "sha256=4c86669b5b4aea47edbaecc833b66c93ea19c690dbecb485376462b723a7bffa")


def client(handler):
    return ApiClient("http://api", "term-01", SECRET, transport=httpx.MockTransport(handler), now=lambda: 1794571200.9)


def test_requests_carry_the_terminal_id_timestamp_and_signature():
    seen = {}

    def handler(request: httpx.Request) -> httpx.Response:
        seen.update(request.headers)
        seen["path"] = request.url.path
        return httpx.Response(200, json={"serverTime": "x", "payment": None})

    assert client(handler).get_state() == {"serverTime": "x", "payment": None}
    assert seen["x-terminal-id"] == "term-01"
    assert seen["x-timestamp"] == "1794571200"
    assert seen["x-signature"] == sign(SECRET, "1794571200", "GET", "/api/terminal/state")
    assert seen["path"] == "/api/terminal/state"


@pytest.mark.parametrize("status,expected", [(200, True), (409, False), (404, False)])
def test_cancel_reports_whether_anything_was_cancelled(status, expected):
    assert client(lambda request: httpx.Response(status, json={})).cancel("abc") is expected


def test_server_errors_and_network_errors_are_retryable():
    with pytest.raises(ApiUnavailable):
        client(lambda request: httpx.Response(503)).get_state()

    def refuse(request):
        raise httpx.ConnectError("connection refused")

    with pytest.raises(ApiUnavailable):
        client(refuse).cancel("abc")


def test_rejected_credentials_are_not_retryable():
    with pytest.raises(ApiRejected):
        client(lambda request: httpx.Response(401, json={})).get_state()


def test_outbox_queues_each_payment_once_and_survives_reopening(tmp_path):
    path = tmp_path / "outbox.sqlite3"
    outbox = Outbox(path)
    outbox.add("a")
    outbox.add("a")
    outbox.add("b")
    outbox.record_failure("a", "down")

    assert Outbox(path).pending() == ["a", "b"]
    outbox.remove("a")
    assert Outbox(path).pending() == ["b"]
