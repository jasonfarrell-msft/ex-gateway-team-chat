import asyncio
from dataclasses import replace
import json

from ai_gateway_client import AiGatewayCompletion, AiGatewayError, GatewayAuthenticationError
import httpx
import pytest

from gateway_chat_api.app import ConversationResponse, Settings, create_app, local_allowed

IDENTITY = "ed743ef9-033d-48b6-87b3-e40181f648d5"
OTHER_ID = "193d2c86-05a2-41cd-abb2-4fef018ad248"
SETTINGS = Settings(
    "https://example.ai.gateway.azure.com/workspace/models/openai/v1/",
    (IDENTITY, OTHER_ID), ("model-one", "model-two"), local_enabled=True,
)


class Gateway:
    def __init__(self, fail_at=0, exception=None, reply=None):
        self.calls, self.fail_at, self.exception = [], fail_at, exception
        self.reply = reply or AiGatewayCompletion("useful tip", "stop")
        self.entered, self.cancelled, self.release = asyncio.Event(), asyncio.Event(), asyncio.Event()
        self.block = False

    async def complete(self, url, model, history, **kwargs):
        return await self._complete(url, model, history, **kwargs)

    async def _complete(self, url, model, history, **kwargs):
        self.calls.append((url, model, tuple(history), kwargs))
        self.entered.set()
        if self.block:
            try:
                await self.release.wait()
            except asyncio.CancelledError:
                self.cancelled.set()
                raise
        if len(self.calls) == self.fail_at:
            raise self.exception or AiGatewayError("gateway_forbidden", "denied", 403)
        return self.reply

    async def aclose(self):
        pass


async def call(app, body=None, *, path="/conversations/stream", method="POST",
               headers=(), server="127.0.0.1", remote="127.0.0.1", disconnect=None, send_fail=None):
    scope = {
        "type": "http", "asgi": {"version": "3.0", "spec_version": "2.4"},
        "http_version": "1.1", "method": method, "scheme": "http",
        "path": path, "raw_path": path.encode(), "query_string": b"", "root_path": "",
        "server": (server, 5171), "client": (remote, 12345),
        "headers": [(b"host", b"localhost:5171"), (b"content-type", b"application/json")] + list(headers),
    }
    data = json.dumps(body if body is not None else {"clientId": IDENTITY, "model": "model-one"}).encode()
    received = False
    messages = []

    async def receive():
        nonlocal received
        if not received:
            received = True
            return {"type": "http.request", "body": data, "more_body": False}
        await (disconnect or asyncio.Event()).wait()
        return {"type": "http.disconnect"}

    async def send(message):
        if send_fail and message["type"] == "http.response.body":
            raise send_fail
        messages.append(message)

    await app(scope, receive, send)
    if not messages:
        return None, None, messages
    status = next(m["status"] for m in messages if m["type"] == "http.response.start")
    response = b"".join(m.get("body", b"") for m in messages)
    return status, response, messages


@pytest.mark.asyncio
@pytest.mark.parametrize("streaming", [False, True])
@pytest.mark.parametrize("local", [False, True])
async def test_ten_exchanges_history_modes_and_contract(streaming, local):
    gateway = Gateway()
    body = {"model": "model-two", **({"runLocally": True} if local else {"clientId": IDENTITY})}
    status, content, messages = await call(
        create_app(settings=SETTINGS, gateway=gateway), body,
        path="/conversations/stream" if streaming else "/conversations",
    )
    assert status == 200 and len(gateway.calls) == 10
    for turn, (_, model, history, kwargs) in enumerate(gateway.calls, 1):
        assert model == "model-two"  # Crossed combinations deliberately reach the gateway.
        assert len(history) == turn * 2 and history[0].role == "system" and history[-1].role == "user"
        assert kwargs == ({} if local else {
            "client_id": IDENTITY, "_max_tokens": 256, "_response_limit": 32768,
            "_history_limit": 262144,
        })
    if streaming:
        records = [json.loads(line) for line in content.splitlines()]
        assert [r["turn"] for r in records[:-1]] == list(range(1, 11))
        assert records[-1] == {"type": "complete", "turns": 10}
        assert records[0]["clientId"] == (None if local else IDENTITY)
        assert records[0]["messages"][-1] == {"role": "assistant", "content": "useful tip"}
    else:
        transcript = json.loads(content)
        assert transcript["turns"] == 10 and len(transcript["messages"]) == 20
    assert b"content-security-policy" in dict(messages[0]["headers"])


@pytest.mark.asyncio
@pytest.mark.parametrize("turn", [1, 4])
@pytest.mark.parametrize("status,code", [(403, "gateway_forbidden"), (401, "gateway_unauthorized"),
                                       (429, "gateway_rate_limited"), (500, "gateway_failure")])
async def test_first_and_midstream_failure(turn, status, code):
    gateway = Gateway(turn, AiGatewayError("gateway_http_error", "private detail", status))
    result, body, _ = await call(create_app(settings=SETTINGS, gateway=gateway))
    if turn == 1:
        assert result == (502 if status == 500 else status)
        detail = json.loads(body)
    else:
        assert result == 200
        records = [json.loads(line) for line in body.splitlines()]
        assert len(records) == turn and records[-1]["type"] == "error"
        assert records[-1]["status"] == (502 if status == 500 else status)
        detail = records[-1]["body"]
    assert detail["error"]["code"] == code and detail["completedTurns"] == turn - 1
    assert b"private" not in body and b'"type":"complete"' not in body
    assert len(gateway.calls) == turn


@pytest.mark.asyncio
@pytest.mark.parametrize("settings,kwargs", [
    (replace(SETTINGS, local_enabled=False), {}),
    (replace(SETTINGS, cloud_host=True), {}),
    (replace(SETTINGS, website_hostname="app.azurewebsites.net"), {}),
    (SETTINGS, {"server": "0.0.0.0"}),
    (SETTINGS, {"remote": "10.0.0.1"}),
    (SETTINGS, {"headers": [(b"x-forwarded-for", b"127.0.0.1")]}),
    (SETTINGS, {"headers": [(b"host", b"evil.test")]}),
])
async def test_local_gate_before_any_auth(settings, kwargs):
    gateway = Gateway()
    status, _, _ = await call(create_app(settings=settings, gateway=gateway),
                               {"model": "model-one", "runLocally": True}, **kwargs)
    assert status == 403 and not gateway.calls


@pytest.mark.asyncio
@pytest.mark.parametrize("server,remote", [("::1", "::1"), ("127.0.0.1", "::ffff:127.0.0.1")])
async def test_ipv6_or_mapped_loopback(server, remote):
    status, _, _ = await call(create_app(settings=SETTINGS, gateway=Gateway()),
                               {"model": "model-one", "runLocally": True}, server=server, remote=remote)
    assert status == 200


@pytest.mark.parametrize("host", [
    b"evil@localhost:5171", b"localhost/path", b"localhost:bad",
    b"localhost:99999", b"localhost:0", b" localhost", b"localhost#fragment",
    b"localhost?query", b"localhost\\evil",
])
def test_local_host_must_be_a_valid_authority(host):
    assert not local_allowed({
        "headers": [(b"host", host)], "server": ("127.0.0.1", 5171), "client": ("127.0.0.1", 1234),
    }, SETTINGS)


@pytest.mark.asyncio
@pytest.mark.parametrize("body", [
    {"model": "model-one"}, {"model": "model-one", "clientId": "unknown"},
    {"model": "unknown", "clientId": IDENTITY},
    {"model": "model-one", "runLocally": True, "clientId": None},
    {"model": "model-one", "runLocally": True, "CLIENTID": ""},
    {"model": "model-one", "runLocally": "true"}, [],
])
async def test_invalid_selection_never_calls_gateway(body):
    gateway = Gateway()
    status, _, _ = await call(create_app(settings=SETTINGS, gateway=gateway), body)
    assert status == 400 and not gateway.calls


@pytest.mark.asyncio
@pytest.mark.parametrize("headers", [
    [(b"origin", b"https://evil.test")], [(b"sec-fetch-site", b"same-origin")],
    [(b"cookie", b"session=value")],
    [(b"origin", b"http://localhost:5171"), (b"sec-fetch-site", b"cross-site")],
    [(b"origin", b"http://localhost:5171"), (b"origin", b"http://localhost:5171")],
])
async def test_origin_csrf_checks(headers):
    gateway = Gateway()
    status, body, _ = await call(create_app(settings=SETTINGS, gateway=gateway), headers=headers)
    assert status == 403 and json.loads(body)["code"] == "invalid_origin" and not gateway.calls


@pytest.mark.asyncio
async def test_same_origin_cookie_request_and_request_bound():
    app = create_app(settings=SETTINGS, gateway=Gateway())
    status, _, _ = await call(app, headers=[
        (b"origin", b"http://localhost:5171"), (b"cookie", b"session=value"),
        (b"sec-fetch-site", b"same-origin"),
    ])
    assert status == 200
    status, _, _ = await call(app, {"padding": "x" * 4096})
    assert status == 413


@pytest.mark.asyncio
@pytest.mark.parametrize("local", [False, True])
async def test_auth_failure_sanitized(local):
    gateway = Gateway(1, GatewayAuthenticationError("private diagnostic"))
    status, body, _ = await call(create_app(settings=SETTINGS, gateway=gateway), {
        "model": "model-one", **({"runLocally": True} if local else {"clientId": IDENTITY}),
    })
    assert status == 503
    assert json.loads(body)["error"]["code"] == ("local_identity_unavailable" if local else "identity_unavailable")
    assert b"private" not in body


@pytest.mark.asyncio
@pytest.mark.parametrize("reply", [
    AiGatewayCompletion("truncated", "length"), AiGatewayCompletion("a" * 4097, "stop"),
    AiGatewayCompletion("\U0001f331" * 2049, "stop"),
])
async def test_web_rejects_truncation_and_utf16_text_bound(reply):
    status, body, _ = await call(create_app(settings=SETTINGS, gateway=Gateway(reply=reply)))
    assert status == 502 and json.loads(body)["error"]["code"] == "invalid_gateway_response"


@pytest.mark.asyncio
async def test_local_history_bound_returns_explicit_error_not_http500():
    gateway = Gateway(reply=AiGatewayCompletion("\u00e9" * 4096, "stop"))
    status, body, _ = await call(create_app(settings=SETTINGS, gateway=gateway), {
        "runLocally": True, "model": "model-one",
    })
    records = [json.loads(line) for line in body.splitlines()]
    assert status == 200 and len(gateway.calls) == 8
    assert records[-1]["type"] == "error" and records[-1]["status"] == 502
    assert records[-1]["body"]["completedTurns"] == 8


@pytest.mark.asyncio
async def test_disconnect_cancels_inference_and_releases_capacity():
    gateway = Gateway()
    gateway.block = True
    app, disconnect = create_app(settings=SETTINGS, gateway=gateway), asyncio.Event()
    task = asyncio.create_task(call(app, disconnect=disconnect))
    await asyncio.wait_for(gateway.entered.wait(), 1)
    disconnect.set()
    status, _, _ = await asyncio.wait_for(task, 1)
    assert status is None and gateway.cancelled.is_set() and app.active == 0
    assert len(gateway.calls) == 1


@pytest.mark.asyncio
async def test_shared_two_permit_limit_and_release():
    gateway = Gateway()
    gateway.block = True
    app = create_app(settings=SETTINGS, gateway=gateway)
    first = asyncio.create_task(call(app))
    second = asyncio.create_task(call(app, path="/conversations"))
    for _ in range(100):
        if len(gateway.calls) == 2:
            break
        await asyncio.sleep(0)
    assert len(gateway.calls) == 2 and app.active == 2
    assert (await call(app))[0] == 429
    gateway.release.set()
    await asyncio.wait_for(asyncio.gather(first, second), 1)
    assert app.active == 0


@pytest.mark.asyncio
async def test_delivery_failure_stops_without_another_inference():
    gateway = Gateway()
    app = create_app(settings=SETTINGS, gateway=gateway)
    _, _, messages = await call(app, send_fail=OSError("disconnected"))
    assert len(gateway.calls) == 1 and app.active == 0
    assert len([m for m in messages if m["type"] == "http.response.start"]) == 1


@pytest.mark.asyncio
async def test_health_assets_and_configuration_with_real_transport():
    app = create_app(settings=SETTINGS, gateway=Gateway())
    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=app, client=("127.0.0.1", 1234)),
        base_url="http://localhost:5171",
    ) as client:
        assert (await client.get("/health")).json() == {"status": "ready"}
        html = await client.get("/")
        assert html.status_code == 200 and "Sign out" not in html.text
        assert (await client.get("/app.js")).status_code == 200
        config = (await client.get("/configuration")).json()
        assert config["models"] == list(SETTINGS.models)
        # ASGITransport supplies a hostname, not a proven local socket address.
        assert config["localExecutionAvailable"] is False


@pytest.mark.asyncio
@pytest.mark.parametrize("streaming", [False, True])
async def test_deadline_during_final_delivery_never_restarts_or_appends_error(streaming):
    sent = []

    async def receive():
        await asyncio.Event().wait()

    async def send(message):
        if message["type"] == "http.response.body" and not message.get("more_body", False):
            await asyncio.Event().wait()
        sent.append(message)

    response = ConversationResponse(
        Gateway(), SETTINGS, IDENTITY, "model-one", streaming,
        asyncio.get_running_loop().time() + 0.05,
    )
    await asyncio.wait_for(response({"type": "http"}, receive, send), 1)
    assert len([m for m in sent if m["type"] == "http.response.start"]) == 1
    content = b"".join(m.get("body", b"") for m in sent)
    if streaming:
        records = [json.loads(line) for line in content.splitlines()]
        assert records[-1] == {"type": "complete", "turns": 10}
        assert all(record["type"] != "error" for record in records)


@pytest.mark.asyncio
async def test_deadline_before_first_reply_is_http504():
    gateway = Gateway()
    gateway.block = True
    sent = []

    async def receive():
        await asyncio.Event().wait()

    async def send(message):
        sent.append(message)

    await ConversationResponse(
        gateway, SETTINGS, IDENTITY, "model-one", True,
        asyncio.get_running_loop().time() + 0.02,
    )({"type": "http"}, receive, send)
    assert sent[0]["status"] == 504 and gateway.cancelled.is_set()
    assert len(gateway.calls) == 1
