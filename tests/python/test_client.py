import asyncio
import json
from types import SimpleNamespace

from azure.core.exceptions import ClientAuthenticationError
import httpx
import pytest

from ai_gateway_client import (
    AiGatewayClient, AiGatewayError, AiGatewayMessage, GatewayAuthenticationError,
)

URL = "https://example.ai.gateway.azure.com/workspace/models/openai/v1/"
IDENTITY = "ed743ef9-033d-48b6-87b3-e40181f648d5"


class Credential:
    def __init__(self, fail=False):
        self.fail, self.scopes, self.closed = fail, [], False

    async def get_token(self, scope):
        self.scopes.append(scope)
        if self.fail:
            raise ClientAuthenticationError("sensitive diagnostic")
        return SimpleNamespace(token="synthetic-test-value")

    async def close(self):
        self.closed = True


class Bytes(httpx.AsyncByteStream):
    def __init__(self, body):
        self.body, self.closed = body, False

    async def __aiter__(self):
        for start in range(0, len(self.body), 1000):
            yield self.body[start:start + 1000]

    async def aclose(self):
        self.closed = True


def success(content="tip", finish="stop", **extra):
    return {"choices": [{"finish_reason": finish,
                         "message": {"role": "assistant", "content": content, **extra}}]}


def response(payload=None, status=200, headers=None):
    return httpx.Response(status, stream=Bytes(json.dumps(
        payload if payload is not None else success()
    ).encode()), headers=headers)


@pytest.mark.asyncio
@pytest.mark.parametrize("managed", [False, True])
async def test_exact_credential_payload_url_and_lifecycle(managed):
    cli, uami, selected, requests = Credential(), Credential(), [], []

    async def handle(request):
        requests.append(request)
        return response()

    async with AiGatewayClient(
        _transport=httpx.MockTransport(handle), _cli_factory=lambda: cli,
        _managed_factory=lambda identity: selected.append(identity) or uami,
    ) as client:
        history = [AiGatewayMessage("system", "system"), AiGatewayMessage("user", "question")]
        for _ in range(2):
            reply = await client.complete(URL, "model", history, **({"client_id": IDENTITY} if managed else {}))
            assert reply.content == "tip" and reply.finish_reason == "stop"
        assert selected == ([IDENTITY] if managed else [])
        assert (uami if managed else cli).scopes == ["https://ai.gateway.azure.com/.default"] * 2
        assert not (cli if managed else uami).scopes
    assert (uami if managed else cli).closed
    assert str(requests[0].url) == URL.rstrip("/") + "/chat/completions"
    assert json.loads(requests[0].content) == {
        "model": "model", "max_completion_tokens": 1024,
        "messages": [{"role": "system", "content": "system"}, {"role": "user", "content": "question"}],
    }


@pytest.mark.asyncio
async def test_managed_failure_never_falls_back_or_exposes_diagnostic():
    cli, uami = Credential(), Credential(fail=True)
    async with AiGatewayClient(_cli_factory=lambda: cli, _managed_factory=lambda _: uami) as client:
        with pytest.raises(GatewayAuthenticationError) as caught:
            await client.complete(URL, "model", "question", client_id=IDENTITY)
    assert "sensitive" not in str(caught.value) and not cli.scopes


@pytest.mark.asyncio
@pytest.mark.parametrize("value", [None, "", "not-an-id", "00000000-0000-0000-0000-000000000000"])
async def test_explicit_invalid_identity_never_uses_cli(value):
    cli = Credential()
    async with AiGatewayClient(_cli_factory=lambda: cli) as client:
        with pytest.raises(ValueError):
            await client.complete(URL, "model", "question", client_id=value)
    assert not cli.scopes


@pytest.mark.asyncio
@pytest.mark.parametrize("url", [
    URL.replace("https:", "http:"), URL.replace(".com/", ".com.evil.test/"),
    URL.replace("example.", ""), URL.replace(".com/", ".com:444/"),
    URL.replace("https://", "https://user@"), URL + "?", URL + "#",
    URL.replace("/workspace/", "/../workspace/"), URL.replace("/workspace/", "/%2e/workspace/"),
    "https://example.ai.gateway.azure.com/wrong", URL + "\n",
])
async def test_reject_url_before_auth(url):
    credential = Credential()
    async with AiGatewayClient(_cli_factory=lambda: credential) as client:
        with pytest.raises(ValueError):
            await client.complete(url, "model", "question")
    assert not credential.scopes


@pytest.mark.asyncio
@pytest.mark.parametrize("status", [403, 401, 429, 500, 302])
async def test_real_upstream_status_and_no_redirect(status):
    requests = []

    async def handle(request):
        requests.append(request)
        return response({"sensitive": "never expose body"}, status, {"location": "https://evil.test"})

    async with AiGatewayClient(_transport=httpx.MockTransport(handle), _cli_factory=Credential) as client:
        with pytest.raises(AiGatewayError) as caught:
            await client.complete(URL, "model", "question")
    assert len(requests) == 1 and caught.value.status_code == status
    assert caught.value.code == ("gateway_forbidden" if status == 403 else "gateway_http_error")
    assert "sensitive" not in str(caught.value)


@pytest.mark.asyncio
@pytest.mark.parametrize("payload", [
    {}, [], {"choices": []}, {"choices": [None]}, success(content=""),
    success(content=[{"type": "text", "text": "unsupported"}]),
    success(finish="tool_calls"), success(tool_calls=[]), success(refusal="denied"),
])
async def test_reject_unsupported_success(payload):
    async with AiGatewayClient(
        _transport=httpx.MockTransport(lambda _: response(payload)), _cli_factory=Credential,
    ) as client:
        with pytest.raises(AiGatewayError) as caught:
            await client.complete(URL, "model", "question")
    assert caught.value.code == "invalid_gateway_response" and caught.value.status_code == 200


@pytest.mark.asyncio
async def test_length_result_and_full_endpoint():
    async with AiGatewayClient(
        _transport=httpx.MockTransport(lambda _: response(success(finish="length"))),
        _cli_factory=Credential,
    ) as client:
        assert (await client.complete(URL + "chat/completions/", "model", "q")).finish_reason == "length"


@pytest.mark.asyncio
async def test_oversize_response_closed_and_compression_rejected():
    for body, headers in [(b" " * (1024 * 1024 + 1), {}), (b"x", {"content-encoding": "gzip"})]:
        stream = Bytes(body)
        async with AiGatewayClient(
            _transport=httpx.MockTransport(lambda _: httpx.Response(200, stream=stream, headers=headers)),
            _cli_factory=Credential,
        ) as client:
            with pytest.raises(AiGatewayError):
                await client.complete(URL, "model", "q")
        assert stream.closed


@pytest.mark.asyncio
async def test_no_cookie_replay_under_concurrency():
    requests = []

    async def handle(request):
        requests.append(request)
        return response(headers={"set-cookie": "unsafe=value; Path=/; Secure"})

    async with AiGatewayClient(
        _transport=httpx.MockTransport(handle), _cli_factory=Credential,
    ) as client:
        await client.complete(URL, "model", "q")
        await asyncio.gather(*(client.complete(URL, "model", "q") for _ in range(2)))
        assert not list(client._http.cookies.jar)
    assert all("cookie" not in request.headers for request in requests)


@pytest.mark.asyncio
@pytest.mark.parametrize("prompt", [
    [], [AiGatewayMessage("assistant", "last")], [AiGatewayMessage("user", " ")],
    [AiGatewayMessage("tool", "unsupported")], "a" * 65537,
    [AiGatewayMessage("user", "a")] * 65,
])
async def test_history_bounds_before_auth(prompt):
    credential = Credential()
    async with AiGatewayClient(_cli_factory=lambda: credential) as client:
        with pytest.raises(ValueError):
            await client.complete(URL, "model", prompt)
    assert not credential.scopes


@pytest.mark.asyncio
@pytest.mark.parametrize("stage", ["credential", "body"])
async def test_cancellation_reaches_auth_and_response_body(stage):
    entered, cancelled = asyncio.Event(), asyncio.Event()

    class SlowCredential(Credential):
        async def get_token(self, scope):
            entered.set()
            try:
                await asyncio.Event().wait()
            finally:
                cancelled.set()

    class SlowBytes(Bytes):
        async def __aiter__(self):
            entered.set()
            try:
                await asyncio.Event().wait()
                yield b""
            finally:
                cancelled.set()

    stream = SlowBytes(b"")
    async with AiGatewayClient(
        _transport=httpx.MockTransport(lambda _: httpx.Response(200, stream=stream)),
        _cli_factory=SlowCredential if stage == "credential" else Credential,
    ) as client:
        task = asyncio.create_task(client.complete(URL, "model", "q"))
        await asyncio.wait_for(entered.wait(), 1)
        task.cancel()
        with pytest.raises(asyncio.CancelledError):
            await task
        assert cancelled.is_set()
        if stage == "body":
            assert stream.closed
