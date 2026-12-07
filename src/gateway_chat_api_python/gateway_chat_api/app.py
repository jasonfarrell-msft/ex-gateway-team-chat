"""Same-origin JSON/NDJSON garden chat with explicit identity selection."""

import asyncio
from contextlib import asynccontextmanager
from dataclasses import dataclass
import ipaddress
import json
import logging
import os
from pathlib import Path
from urllib.parse import urlsplit

from ai_gateway_client import (
    AiGatewayClient, AiGatewayError, AiGatewayMessage, GatewayAuthenticationError,
)
from ai_gateway_client.client import SCOPE, _client_id, _endpoint
import httpx
from starlette.applications import Starlette
from starlette.requests import ClientDisconnect, Request
from starlette.responses import FileResponse, JSONResponse, Response
from starlette.routing import Route

LOG = logging.getLogger(__name__)
SYSTEM = "You are helping plan a small community vegetable garden. Give one short practical tip per reply, at most 60 words. Do not call tools."
CSP = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; base-uri 'none'; object-src 'none'; frame-ancestors 'none'; form-action 'self'"


def asset_root() -> Path:
    packaged = Path(__file__).parent / "_assets"
    if packaged.is_dir():
        return packaged
    return Path(__file__).resolve().parents[2] / "GatewayChat.Api" / "wwwroot"


@dataclass(frozen=True)
class Settings:
    gateway_url: str
    client_ids: tuple[str, ...]
    models: tuple[str, ...]
    labels: tuple[str, ...] = ()
    local_enabled: bool = False
    website_hostname: str = ""
    cloud_host: bool = False

    def __post_init__(self):
        _endpoint(self.gateway_url)
        if not 1 <= len(self.client_ids) <= 16 or not 1 <= len(self.models) <= 16:
            raise ValueError("Configure 1-16 UAMIs and models.")
        for identity in self.client_ids:
            _client_id(identity)
        if any(not isinstance(m, str) or not m.strip() or len(m) > 128 for m in self.models):
            raise ValueError("Configure nonblank model aliases up to 128 characters.")

    @classmethod
    def from_environment(cls):
        path = asset_root() / "appsettings.json"
        if not path.exists():
            path = asset_root().parent / "appsettings.json"
        gateway = json.loads(path.read_text(encoding="utf-8"))["Gateway"]
        if gateway["TokenScope"] != SCOPE:
            raise ValueError("Only the fixed Azure AI Gateway scope is supported.")
        return cls(
            os.getenv("GATEWAY_BASE_URL", gateway["BaseUrl"]),
            tuple(os.environ["GATEWAY_CLIENT_IDS"].split(",")) if "GATEWAY_CLIENT_IDS" in os.environ
            else tuple(gateway["AllowedClientIds"]),
            tuple(os.environ["GATEWAY_MODELS"].split(",")) if "GATEWAY_MODELS" in os.environ
            else tuple(gateway["AllowedModels"]),
            tuple(gateway.get("IdentityLabels", ())),
            os.getenv("LocalExecution__Enabled", "").lower() == "true",
            os.getenv("WEBSITE_HOSTNAME", ""),
            any(os.getenv(key) for key in ("WEBSITE_HOSTNAME", "WEBSITE_SITE_NAME", "WEBSITE_INSTANCE_ID")),
        )


def _loopback(value) -> bool:
    try:
        address = ipaddress.ip_address(value)
        if isinstance(address, ipaddress.IPv6Address) and address.ipv4_mapped:
            address = address.ipv4_mapped
        return address.is_loopback
    except ValueError:
        return False


def local_allowed(scope, settings: Settings) -> bool:
    headers = list(scope["headers"])
    hosts = [v.decode("latin-1") for k, v in headers if k.lower() == b"host"]
    try:
        if len(hosts) != 1 or any(
            char.isspace() or ord(char) < 33 or ord(char) == 127 or char in "\\/?#@"
            for char in hosts[0]
        ):
            return False
        authority = urlsplit("//" + hosts[0])
        if (
            authority.username is not None or authority.password is not None
            or authority.path or authority.query or authority.fragment
            or authority.port == 0
        ):
            return False
        host = authority.hostname
    except ValueError:
        return False
    # Forwarded identity/address headers never grant access to developer credentials.
    proxy = any(k.lower() in (b"forwarded", b"x-forwarded-for", b"x-forwarded-host",
                              b"x-forwarded-proto") for k, _ in headers)
    server, client = scope.get("server"), scope.get("client")
    return bool(
        settings.local_enabled and not settings.cloud_host and not settings.website_hostname
        and not proxy and server and client and _loopback(server[0]) and _loopback(client[0])
        and host and (host.lower() == "localhost" or _loopback(host))
    )


def error(status, code, message, completed=None):
    detail = {"code": code, "message": message}
    return JSONResponse(detail if completed is None else {
        "error": detail, "completedTurns": completed,
    }, status_code=status)


class _ConversationFailure(Exception):
    def __init__(self, status, code, message):
        self.status, self.code, self.message = status, code, message


class _DeliveryFailure(Exception):
    pass


def _failure(exc, local):
    if isinstance(exc, GatewayAuthenticationError):
        return _ConversationFailure(
            503, "local_identity_unavailable" if local else "identity_unavailable",
            "The local Azure CLI identity is unavailable. Sign in with az login in the server's environment."
            if local else "The selected managed identity is unavailable. Use an Azure host with that identity attached.",
        )
    if isinstance(exc, AiGatewayError):
        if exc.code == "invalid_gateway_response":
            return _ConversationFailure(502, exc.code, "AI Gateway did not return a complete text response.")
        status, code, message = {
            403: (403, "gateway_forbidden", "AI Gateway denied access to the selected model."),
            401: (401, "gateway_unauthorized", "AI Gateway rejected the selected credential."),
            429: (429, "gateway_rate_limited", "AI Gateway rate or quota limit reached."),
            408: (504, "gateway_timeout", "AI Gateway timed out."),
            504: (504, "gateway_timeout", "AI Gateway timed out."),
        }.get(exc.status_code, (502, "gateway_failure", "AI Gateway could not complete the request."))
        return _ConversationFailure(status, code, message)
    if isinstance(exc, TimeoutError):
        return _ConversationFailure(504, "conversation_timeout", "The conversation exceeded its time limit.")
    return _ConversationFailure(502, "gateway_unavailable", "Could not reach AI Gateway.")


class ConversationResponse(Response):
    def __init__(self, gateway, settings, identity, model, streaming, deadline):
        super().__init__()
        self.gateway, self.settings, self.identity = gateway, settings, identity
        self.model, self.streaming, self.deadline = model, streaming, deadline

    async def __call__(self, scope, receive, send):
        async def watch_disconnect():
            while True:
                if (await receive())["type"] == "http.disconnect":
                    return

        work = asyncio.create_task(self._run(scope, receive, send))
        disconnect = asyncio.create_task(watch_disconnect())
        try:
            done, _ = await asyncio.wait((work, disconnect), return_when=asyncio.FIRST_COMPLETED)
            if work in done:
                try:
                    await work
                except _DeliveryFailure:
                    LOG.warning("Conversation delivery stopped; inference cancelled.")
        finally:
            for task in (work, disconnect):
                task.cancel()
            await asyncio.gather(work, disconnect, return_exceptions=True)

    async def _run(self, scope, receive, send):
        completed, committed, terminal = 0, False, False
        history = [AiGatewayMessage("system", SYSTEM)]

        async def deliver(message):
            nonlocal committed
            if message["type"] == "http.response.start":
                committed = True
            try:
                await asyncio.wait_for(send(message), timeout=5)
            except (TimeoutError, OSError):
                raise _DeliveryFailure from None

        async def event(value):
            nonlocal terminal
            if not committed:
                await deliver({"type": "http.response.start", "status": 200, "headers": [
                    (b"content-type", b"application/x-ndjson"), (b"x-accel-buffering", b"no"),
                ]})
            if value["type"] == "complete":
                # A partially delivered success marker must never be followed by an error.
                terminal = True
            await deliver({"type": "http.response.body",
                           "body": (json.dumps(value, separators=(",", ":")) + "\n").encode(),
                           "more_body": True})

        try:
            async with asyncio.timeout_at(self.deadline):
                for turn in range(1, 11):
                    prompt = (
                        "How should we start planning a small community vegetable garden?" if turn == 1
                        else f"Garden planning step {turn} of 10: give the next useful tip without repeating earlier advice."
                    )
                    history.append(AiGatewayMessage("user", prompt))
                    if self.identity is None:
                        if sum(len(m.content.encode("utf-8")) for m in history) > 65536:
                            raise AiGatewayError("invalid_gateway_response", "Local history exceeded its bound.", 200)
                        reply = await self.gateway.complete(self.settings.gateway_url, self.model, history)
                    else:
                        reply = await self.gateway._complete(
                            self.settings.gateway_url, self.model, history, client_id=self.identity,
                            _max_tokens=256, _response_limit=32768, _history_limit=262144,
                        )
                    # .NET counts UTF-16 code units, not Python code points.
                    if reply.finish_reason != "stop" or len(reply.content.encode("utf-16-le")) // 2 > 4096:
                        raise AiGatewayError("invalid_gateway_response", "Incomplete text.", 200)
                    history.append(AiGatewayMessage("assistant", reply.content))
                    completed += 1
                    if self.streaming:
                        await event({
                            "type": "exchange", "clientId": self.identity, "model": self.model,
                            "turn": turn, "messages": [
                                {"role": m.role, "content": m.content} for m in history[-2:]
                            ],
                        })
                if self.streaming:
                    await event({"type": "complete", "turns": 10})
                    await deliver({"type": "http.response.body", "body": b"", "more_body": False})
                else:
                    await JSONResponse({
                        "clientId": self.identity, "model": self.model, "turns": 10,
                        "messages": [{"role": m.role, "content": m.content} for m in history[1:]],
                    })(scope, receive, deliver)
        except (AiGatewayError, GatewayAuthenticationError, httpx.HTTPError, TimeoutError) as exc:
            failure = _failure(exc, self.identity is None)
            LOG.warning("Conversation failed: code=%s status=%s completedTurns=%s",
                        failure.code, failure.status, completed)
            response = error(failure.status, failure.code, failure.message, completed)
            if terminal or (committed and not self.streaming):
                return
            try:
                async with asyncio.timeout(5):
                    if committed:
                        await event({"type": "error", "status": failure.status,
                                     "body": json.loads(response.body)})
                        await deliver({"type": "http.response.body", "body": b"", "more_body": False})
                    else:
                        await response(scope, receive, deliver)
            except TimeoutError:
                raise _DeliveryFailure from None


class Guards:
    def __init__(self, app, settings):
        self.app, self.settings, self.active = app, settings, 0

    async def __call__(self, scope, receive, send):
        if scope["type"] != "http":
            return await self.app(scope, receive, send)

        async def secure_send(message):
            if message["type"] == "http.response.start":
                message["headers"] = list(message.get("headers", ())) + [
                    (b"content-security-policy", CSP.encode()),
                    (b"x-content-type-options", b"nosniff"),
                    (b"referrer-policy", b"same-origin"), (b"cache-control", b"no-store"),
                ]
            await send(message)

        post = scope["method"] == "POST"
        headers = scope["headers"]
        values = lambda key: [v.decode("latin-1") for k, v in headers if k.lower() == key]
        if post:
            origins, sites, hosts = values(b"origin"), values(b"sec-fetch-site"), values(b"host")
            expected = "https://" + self.settings.website_hostname if self.settings.website_hostname else (
                scope["scheme"] + "://" + hosts[0] if len(hosts) == 1 else ""
            )
            if (
                (origins and origins != [expected]) or (sites and sites != ["same-origin"])
                or (not origins and (values(b"cookie") or sites))
            ):
                return await error(403, "invalid_origin", "Use this application's same-origin interface.")(
                    scope, receive, secure_send
                )
        limited = post and scope["path"] in ("/conversations", "/conversations/stream")
        if limited and self.active >= 2:
            return await error(429, "too_many_requests", "Two conversations are already running.")(
                scope, receive, secure_send
            )
        if limited:
            self.active += 1
        try:
            await self.app(scope, receive, secure_send)
        finally:
            if limited:
                self.active -= 1


def create_app(*, settings: Settings | None = None, gateway=None):
    """ASGI factory. Never enable proxy-header rewriting for local CLI mode."""
    settings = settings or Settings.from_environment()
    gateway = gateway or AiGatewayClient()

    @asynccontextmanager
    async def lifespan(app):
        try:
            yield
        finally:
            await gateway.aclose()

    async def configuration(request):
        return JSONResponse({
            "identities": [{"clientId": identity, "label": (
                settings.labels[index] if index < len(settings.labels) else identity
            )} for index, identity in enumerate(settings.client_ids)],
            "models": list(settings.models),
            "localExecutionAvailable": local_allowed(request.scope, settings),
        })

    async def health(request):
        return JSONResponse({"status": "ready"})

    async def conversation(request: Request):
        deadline = asyncio.get_running_loop().time() + 180
        if request.headers.get("content-type", "").split(";")[0].strip().lower() != "application/json":
            return error(415, "unsupported_media_type", "Send application/json.")
        body = bytearray()
        try:
            async with asyncio.timeout(10):
                async for chunk in request.stream():
                    if len(body) + len(chunk) > 4096:
                        return error(413, "request_too_large", "Request body must not exceed 4096 bytes.")
                    body.extend(chunk)
            data = json.loads(body)
            if not isinstance(data, dict):
                raise ValueError
            # Match .NET's case-insensitive property binding without hiding ID presence.
            data = {key.lower(): value for key, value in data.items()}
            local = data.get("runlocally", False)
            if type(local) is not bool:
                raise ValueError
        except (ValueError, UnicodeError, RecursionError):
            return error(400, "invalid_request", "Send a JSON object with clientId and model.")
        except TimeoutError:
            return error(408, "request_timeout", "Request body timed out.")
        except ClientDisconnect:
            return Response(status_code=499)
        if local and not local_allowed(request.scope, settings):
            return error(403, "local_execution_forbidden",
                         "Local CLI mode is available only on an explicitly enabled loopback development host.")
        identity, model = data.get("clientid"), data.get("model")
        if local:
            valid_identity = "clientid" not in data
        else:
            valid_identity = isinstance(identity, str) and identity.lower() in {
                item.lower() for item in settings.client_ids
            }
        if not valid_identity or not isinstance(model, str) or model not in settings.models:
            return error(400, "invalid_selection", "Select a configured clientId and model.")
        return ConversationResponse(
            gateway, settings, None if local else identity, model,
            request.url.path.endswith("/stream"), deadline,
        )

    async def asset(request):
        name = request.path_params.get("name", "index.html")
        if name not in ("index.html", "styles.css", "app.js"):
            return Response(status_code=404)
        return FileResponse(asset_root() / name)

    app = Starlette(routes=[
        Route("/configuration", configuration), Route("/health", health),
        Route("/conversations", conversation, methods=["POST"]),
        Route("/conversations/stream", conversation, methods=["POST"]),
        Route("/", asset), Route("/{name}", asset),
    ], lifespan=lifespan)
    return Guards(app, settings)
