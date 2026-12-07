# Python counterparts

Two additive Python 3.12+ projects preserve the .NET implementations:

| Project | Distribution / import | Purpose |
|---|---|---|
| `src/ai_gateway_client_python` | `teamchat-ai-gateway-client` / `ai_gateway_client` | One asynchronous text completion |
| `src/gateway_chat_api_python` | `teamchat-gateway-web` / `gateway_chat_api` | Same dark UI, configuration, JSON and NDJSON conversation APIs |

Both distributions are version `0.1.0`. Python 3.13 is used for repository
verification. Dependencies are pinned to supported stable releases. Uvicorn
0.55.0 is pinned because the newer 0.56.0 wheel was unavailable through the
reachable package index during validation. No package is published to any feed.
Starlette supplies routing/static files; a small ASGI response retains the
original first-error HTTP status instead of prematurely starting a 200 stream.

## Build and install locally

From the repository root with Python 3.12+:

```bash
bash scripts/build-python.sh
artifacts/python-venv/bin/python -m pytest -q tests/python
```

The script builds both wheels into `artifacts/python/packages`, downloads runtime
dependency wheels there, and installs **only from that folder** into an isolated
repository-local virtual environment. Initial build-tool/dependency downloads
need access to the configured Python package index; there is no upload step or
global package/source change. Rebuild after source edits. Generated artifacts,
virtual environments, caches and wheels are ignored by git.

A separate consumer can install without any package index once that folder is
populated (dependency wheels are platform-specific):

```bash
python3 -m venv artifacts/python-consumer
artifacts/python-consumer/bin/python -m pip install --no-index \
  --find-links artifacts/python/packages \
  teamchat-ai-gateway-client==0.1.0 teamchat-gateway-web==0.1.0
```

To build either source distribution as well, use
`artifacts/python-venv/bin/python -m build --outdir artifacts/python/packages`
followed by its project directory. The web sdist carries the bundled UI/config,
so rebuilding that sdist does not require the .NET checkout.

## Library API

```python
from ai_gateway_client import AiGatewayClient, AiGatewayMessage, AiGatewayError

async def ask(gateway_url, model, attached_uami_client_id):
    async with AiGatewayClient() as client:
        local = await client.complete(gateway_url, model, "Give one garden tip.")
        hosted = await client.complete(
            gateway_url, model,
            [AiGatewayMessage("system", "Be brief."),
             AiGatewayMessage("user", "Give one garden tip.")],
            client_id=attached_uami_client_id,
        )
        return local.content, hosted.content
```

`complete(gateway_url, model, prompt_or_messages, *, client_id=...)` returns
`AiGatewayCompletion(content, finish_reason)`. The prompt argument is named
`prompt`; it accepts either text or a sequence of immutable `AiGatewayMessage`.
Omitting `client_id` uses **only AzureCliCredential**, with the Azure CLI account
already signed in in the server's environment and a ten-second CLI process
timeout. It never logs in or switches accounts. Supplying a nonempty GUID uses
**only ManagedIdentityCredential** for that exact UAMI, which must be attached
to the Azure host. Explicit `None`/empty IDs are invalid. No developer, environment
or human fallback occurs. A Mac normally cannot acquire an Azure UAMI.

The fixed scope is `https://ai.gateway.azure.com/.default`. The caller must trust
the gateway owner and have the requested model role. HTTPS/port 443 and a DNS
suffix `.ai.gateway.azure.com` are required. Pass the
`.../models/openai/v1/` base or full `.../models/openai/v1/chat/completions`
endpoint, retaining any workspace prefix. Userinfo, query/fragment delimiters,
custom ports, encoded paths and dot segments are rejected before authentication.
The DNS suffix is defense in depth, not proof the caller owns/trusts that gateway.

There are no cookies, redirects, inference retries or environment HTTP proxy
settings. Managed-identity transport retries are disabled. Each call has a
120-second overall deadline covering authentication, HTTP and response reading.
Cancel the awaiting task for cancellation; deadline expiry raises `TimeoutError`.
SDK credential errors become sanitized `GatewayAuthenticationError`; network
errors remain `httpx.HTTPError`. No raw upstream body/token is logged or put in
library error messages.

History must contain 1-64 nonblank system/user/assistant messages, end in user,
and stay within 65,536 UTF-8 content bytes. Output is capped at 1,024 tokens and
one MiB of **uncompressed** JSON. Compressed responses are deliberately rejected
to avoid decompression-before-bounds hazards. Only a single assistant text choice
with `stop` or `length` and no tools/refusal is supported; inspect `finish_reason`
for truncation. `AiGatewayError.code` distinguishes `gateway_forbidden`,
`gateway_http_error`, and `invalid_gateway_response`; `status_code` retains
the actual upstream status, including 2xx for unsupported successful bodies.

One-call consumer example (normal inference charges apply):

```bash
artifacts/python-consumer/bin/python examples/python_local_consumer.py \
  'https://YOUR-GATEWAY.ai.gateway.azure.com/default/models/openai/v1/' \
  YOUR_MODEL 'Give one short garden tip.'
# On an Azure host with an attached identity, append: --client-id YOUR_UAMI_GUID
```

## Run the Python web app

Leave the .NET server on 5170 alone; the Python example uses **5171**:

```bash
LocalExecution__Enabled=true artifacts/python-venv/bin/python -m uvicorn \
  gateway_chat_api:create_app --factory --host 127.0.0.1 --port 5171 \
  --workers 1 --no-proxy-headers
```

Open `http://localhost:5171/`. Launching/health/configuration does not call a
model. Starting a conversation makes ten sequential inference calls with history
and can incur charges. The server does not run `az login` for you.

The default nonsecret gateway URL, identities, models and labels come from the
existing .NET `appsettings.json`. Optional environment variables
`GATEWAY_BASE_URL`, `GATEWAY_CLIENT_IDS` (comma-separated GUIDs), and
`GATEWAY_MODELS` (comma-separated model names) override these. Labels remain
display-only. No configuration contains keys or client secrets.

| Route | Contract |
|---|---|
| `GET /health` | `{"status":"ready"}`; not authentication/inference proof |
| `GET /configuration` | `identities`, `models`, `localExecutionAvailable` |
| `POST /conversations` | `{clientId,model,turns:10,messages:[20 user/assistant messages]}` |
| `POST /conversations/stream` | NDJSON `exchange` records, then explicit `complete` or `error` |

Managed requests contain `{"clientId":"ALLOWLISTED_GUID","model":"ALLOWED_MODEL"}`.
Cross-pairs intentionally reach the gateway, preserving its actual model403.
Local requests contain `{"model":"ALLOWED_MODEL","runLocally":true}` with
**no clientId property**, even null or a differently cased key. JSON is bounded
to 4096 bytes; local mode requires explicit opt-in, no App Service `WEBSITE_*`
markers, actual local and remote socket loopback addresses, and a loopback Host.
Forwarded address headers never grant local access; requests containing them are
rejected for local mode. Do not enable proxy-header rewriting or put local CLI
mode behind a proxy. Without verified socket addresses local mode fails closed.

```bash
curl -sS http://localhost:5171/health
curl -N http://localhost:5171/conversations/stream \
  -H 'Content-Type: application/json' \
  -d '{"model":"gpt-54-mini-deployment","runLocally":true}'
```

The second command performs real inference; it is **not** needed to test startup.

## Security, parity and boundaries

The frontend is exactly the canonical .NET HTML/CSS/JavaScript, including dark
surfaces, Run Locally control, immediate activity, safe text rendering and
per-exchange updates. There are **no frontend login/logout controls**. Wheels
copy these assets at build time; a new wheel is needed after a canonical UI edit.
No .NET source/asset is moved or changed by building/running Python.

**Hosted authentication is external.** This Python process, like the standalone
.NET server, does not independently validate App Service session cookies, Entra
groups or bearer tokens. Protected deployments need platform authentication on
every route; identity headers alone are not authentication.

The separately approved [adjacent sandbox deployment](../infra/python/README.md)
deliberately disables inbound Entra/group checks on both public HTTPS apps:
anyone can invoke models and incur charges. This is an explicit sandbox
exception, not the recommended production boundary. It retains outbound exact
UAMI authentication/RBAC, TLS and SCM deployment authorization, and upgrades
only the existing shared plan to S1. It does not deploy .NET code or modify
registrations/identities/permissions. Local CLI mode remains unavailable when
any App Service marker is present, even if a request forges local mode.

Both POST routes retain exact same-origin Origin/Sec-Fetch-Site/cookie checks and
a shared two-run, zero-queue concurrency cap **per process**. Use one worker for
parity; replicas multiply the cap. A slow request body is rejected after ten
seconds. A conversation has a three-minute deadline, with up to five additional
seconds to deliver a terminal error; each response write has a five-second
cancellation deadline. Timeouts/cancellation rely on cooperative asynchronous
dependencies, not a process-killing wall-clock guarantee. Disconnects cancel in-flight authentication/inference and
release capacity. Cancellation may not prevent charges already incurred upstream.

Hosted calls use only the selected UAMI with a 256-token reply cap, 32-KiB JSON
bound, complete `stop` text and at most 4096 UTF-16 code units per reply.
The private shared transport allows 256 KiB of hosted history to accommodate
all ten bounded Unicode exchanges; the public/local client keeps its 64-KiB
content bound and 1024-token output cap. If local accumulated history exceeds
that client bound, the conversation is rejected as unsupported rather than
discarding earlier turns. The app deliberately rejects truncated replies.

First-inference failures before response commitment retain actual HTTP statuses
(including gateway403). A delivery failure after HTTP headers are committed
cannot change the status, even if the first exchange has not yet been delivered.
Later failures retain already rendered exchanges and emit an NDJSON
`{"type":"error","status":...,"body":{"error":...,"completedTurns":...}}`
record; EOF alone is not success. CLI credential failure is a distinct 503, not
evidence of a gateway denial. Errors are sanitized and logged by code/status/
completed count only, without prompts, bodies, tokens or SDK diagnostics.

Deterministic tests inject fake credentials/transports and exercise histories,
credential modes/no fallback, URL/payload validation, 403, response bounds,
cookie rejection, cancellation, local guards, first/midstream failures and
concurrency. They require no Azure permissions or paid model calls. Live UAMI/
CLI authorization and platform protection are not proved by those tests.
