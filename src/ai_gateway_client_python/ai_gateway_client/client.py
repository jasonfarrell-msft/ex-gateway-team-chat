"""Bounded text completion; no inference retries, redirects, cookies or auth fallback."""

import asyncio
from collections.abc import Callable, Sequence
from dataclasses import asdict, dataclass
from http.cookiejar import CookieJar, DefaultCookiePolicy
import json
import re
from typing import Any
import unicodedata
from urllib.parse import urlsplit, urlunsplit
from uuid import UUID

from azure.core.exceptions import AzureError
from azure.identity.aio import AzureCliCredential, ManagedIdentityCredential
import httpx

SCOPE = "https://ai.gateway.azure.com/.default"
_OMITTED = object()


@dataclass(frozen=True)
class AiGatewayMessage:
    role: str
    content: str


@dataclass(frozen=True)
class AiGatewayCompletion:
    content: str
    finish_reason: str


class AiGatewayError(Exception):
    """Sanitized upstream failure with actual HTTP status (even 200 for invalid text)."""

    def __init__(self, code: str, message: str, status_code: int):
        super().__init__(message)
        self.code = code
        self.status_code = status_code


class GatewayAuthenticationError(Exception):
    """Credential acquisition failed; no SDK diagnostics or tokens are exposed."""


class _RejectCookies(DefaultCookiePolicy):
    def set_ok(self, cookie, request):
        return False

    def return_ok(self, cookie, request):
        return False


def _endpoint(value: str) -> str:
    if not isinstance(value, str) or re.search(r"[\s\\\x00-\x1f\x7f]", value):
        raise ValueError("Supply a trusted HTTPS Azure AI Gateway URL.")
    try:
        uri = urlsplit(value)
        host = uri.hostname or ""
        valid = (
            uri.scheme == "https" and uri.port in (None, 443)
            and host.endswith(".ai.gateway.azure.com")
            and re.fullmatch(r"[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?", host, re.I)
            and uri.username is None and uri.password is None
            and "?" not in value and "#" not in value
        )
    except ValueError:
        valid = False
    if not valid:
        raise ValueError("Use HTTPS port 443 on a trusted *.ai.gateway.azure.com host without credentials/query/fragment.")
    path = uri.path.rstrip("/")
    if "%" in path or any(part in (".", "..") for part in path.split("/")):
        raise ValueError("Encoded or dot-segment gateway paths are unsupported.")
    if path.endswith("/models/openai/v1"):
        path += "/chat/completions"
    elif not path.endswith("/models/openai/v1/chat/completions"):
        raise ValueError("Use models/openai/v1 or its chat/completions endpoint.")
    return urlunsplit(("https", uri.netloc, path, "", ""))


def _client_id(value: Any) -> str:
    if not isinstance(value, str) or not re.fullmatch(
        r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}", value, re.I
    ) or UUID(value).int == 0:
        raise ValueError("Explicit client_id must be a nonempty UAMI client ID GUID.")
    return str(UUID(value))


class AiGatewayClient:
    """Reuse with ``async with``; omitted client_id uses only the existing Azure CLI context.

    An explicit client_id uses only that UAMI. Passing None explicitly is invalid.
    URLs must come from trusted application configuration, not arbitrary end users.
    """

    def __init__(
        self, *, _transport: httpx.AsyncBaseTransport | None = None,
        _cli_factory: Callable[[], Any] | None = None,
        _managed_factory: Callable[[str], Any] | None = None,
    ):
        self._http = httpx.AsyncClient(
            transport=_transport, follow_redirects=False, trust_env=False, timeout=None,
            cookies=CookieJar(policy=_RejectCookies()),
        )
        self._cli_factory = _cli_factory or (lambda: AzureCliCredential(process_timeout=10))
        self._managed_factory = _managed_factory or (
            lambda identity: ManagedIdentityCredential(client_id=identity, retry_total=0)
        )
        self._credentials: dict[str | None, Any] = {}

    async def __aenter__(self):
        return self

    async def __aexit__(self, *exc):
        await self.aclose()

    async def aclose(self):
        try:
            await self._http.aclose()
        finally:
            for credential in self._credentials.values():
                await credential.close()

    async def complete(
        self, gateway_url: str, model: str,
        prompt: str | Sequence[AiGatewayMessage], *, client_id: Any = _OMITTED,
    ) -> AiGatewayCompletion:
        """One inference; cancel the awaiting task to cancel all work. Total deadline: 120s."""
        return await self._complete(gateway_url, model, prompt, client_id=client_id)

    async def _complete(
        self, gateway_url: str, model: str,
        prompt: str | Sequence[AiGatewayMessage], *, client_id: Any = _OMITTED,
        _max_tokens: int = 1024, _response_limit: int = 1024 * 1024,
        _history_limit: int = 65536,
    ) -> AiGatewayCompletion:
        endpoint = _endpoint(gateway_url)
        if not isinstance(model, str) or not model.strip() or len(model) > 128 or any(
            unicodedata.category(char) == "Cc" for char in model
        ):
            raise ValueError("Supply a nonblank model alias up to 128 characters without controls.")
        history = (AiGatewayMessage("user", prompt),) if isinstance(prompt, str) else tuple(prompt)
        if not 1 <= len(history) <= 64 or any(
            not isinstance(message, AiGatewayMessage)
            or message.role not in ("system", "user", "assistant")
            or not isinstance(message.content, str) or not message.content.strip()
            for message in history
        ):
            raise ValueError("Supply 1-64 nonblank system/user/assistant text messages.")
        if history[-1].role != "user" or sum(len(m.content.encode("utf-8")) for m in history) > _history_limit:
            raise ValueError("History must end in user and stay within the UTF-8 byte limit.")
        identity = None if client_id is _OMITTED else _client_id(client_id)
        async with asyncio.timeout(120):
            if identity not in self._credentials:
                self._credentials[identity] = (
                    self._cli_factory() if identity is None else self._managed_factory(identity)
                )
            try:
                token = await self._credentials[identity].get_token(SCOPE)
            except AzureError:
                raise GatewayAuthenticationError("Selected Azure credential is unavailable.") from None
            request = self._http.build_request(
                "POST", endpoint,
                headers={"Authorization": f"Bearer {token.token}", "Accept-Encoding": "identity"},
                json={"model": model, "messages": [asdict(m) for m in history],
                      "max_completion_tokens": _max_tokens},
            )
            request.headers.pop("cookie", None)
            response = await self._http.send(request, stream=True)
            try:
                if not 200 <= response.status_code < 300:
                    forbidden = response.status_code == 403
                    raise AiGatewayError(
                        "gateway_forbidden" if forbidden else "gateway_http_error",
                        "AI Gateway denied access to the requested model." if forbidden
                        else f"AI Gateway returned HTTP {response.status_code}.",
                        response.status_code,
                    )
                # Do not decompress untrusted payloads before applying the byte bound.
                if response.headers.get("content-encoding", "identity").lower() != "identity":
                    raise self._invalid(response.status_code)
                body = bytearray()
                async for chunk in response.aiter_raw(chunk_size=8192):
                    if len(body) + len(chunk) > _response_limit:
                        raise self._invalid(response.status_code)
                    body.extend(chunk)
                try:
                    parsed = json.loads(body)
                    choices = parsed.get("choices")
                    choice = choices[0] if isinstance(choices, list) and len(choices) == 1 else None
                    message = choice.get("message") if isinstance(choice, dict) else None
                    if (
                        not isinstance(message, dict) or message.get("role") != "assistant"
                        or not isinstance(message.get("content"), str) or not message["content"].strip()
                        or choice.get("finish_reason") not in ("stop", "length")
                        or message.get("tool_calls") is not None or message.get("refusal") is not None
                    ):
                        raise self._invalid(response.status_code)
                    message["content"].encode("utf-8")
                except (ValueError, UnicodeError, AttributeError, RecursionError):
                    raise self._invalid(response.status_code) from None
                return AiGatewayCompletion(message["content"], choice["finish_reason"])
            finally:
                await response.aclose()

    @staticmethod
    def _invalid(status: int) -> AiGatewayError:
        return AiGatewayError("invalid_gateway_response", "AI Gateway returned unsupported text.", status)
