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


def test_a_customer_code_is_sent_in_a_signed_body():
    seen = {}

    def handler(request: httpx.Request) -> httpx.Response:
        seen["signature"] = request.headers["x-signature"]
        seen["type"] = request.headers["content-type"]
        seen["body"] = request.content
        return httpx.Response(200, json={})

    assert client(handler).pay_with_code("abc", "QRPOS-C:token") is None
    path = "/api/terminal/payments/abc/pay-with-code"
    assert seen["body"] == b'{"code": "QRPOS-C:token"}'
    assert seen["type"] == "application/json"
    assert seen["signature"] == sign(SECRET, "1794571200", "POST", path, seen["body"])


@pytest.mark.parametrize("status,code", [(400, "invalid_code"), (409, "code_used"), (410, "code_expired"),
                                         (409, "cancelled"), (404, "not_found")])
def test_a_refused_customer_code_reports_the_reason(status, code):
    assert client(lambda request: httpx.Response(status, json={"code": code})).pay_with_code("abc", "c") == code


def test_a_server_error_on_a_customer_code_is_worth_retrying():
    with pytest.raises(ApiUnavailable):
        client(lambda request: httpx.Response(503)).pay_with_code("abc", "c")
