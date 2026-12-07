# AI Gateway team chat

A .NET 10 sandbox demo with a same-origin frontend and API under
`src/GatewayChat.Api`. Static HTML, CSS and JavaScript ship in the same App Service;
there is no separate frontend framework, build pipeline, or hosting plan.
A conversation is **ten model responses**:
ten sequential user/assistant exchanges about planning a community vegetable
garden, with all earlier messages sent on each subsequent call.

The [historical App Service deployment](infra/README.md) originally used **Linux Standard S1** in the
client sandbox, has both existing managed identities attached, and requires the
existing **team-chat-users** Entra group. After separate deployment approval,
both permitted ten-response conversations and both actual gateway-denied
cross-pairs were observed live. The deployment docs contain the endpoint,
authentication scope, results and unresolved CLI startup-monitor caveat.

## Use the frontend

Open [.NET Team chat](https://app-client-sandbox-teamchat-eus2-mx01.azurewebsites.net/)
or the adjacent [Python Team chat](https://app-client-sandbox-teamchat-py-eus2-mx01.azurewebsites.net/).
The approved [adjacent deployment](infra/python/README.md) deliberately disables
inbound Entra/group authentication on **both** sandbox apps. They share the
existing plan, explicitly upgraded from F1 Free to **Standard S1, one worker**.

**Anonymous public callers can invoke models and incur charges.** This is an
explicitly accepted sandbox exposure, not a production security recommendation.
There are no frontend sign-in/sign-out controls. Outbound calls still use only
the selected managed identity and its gateway/model permissions; no secrets,
human-credential fallback or gateway RBAC changes are introduced.

Choose **Managed identity** and **Gateway model**, then start a conversation.
Both identity/model cross-pairs remain selectable: the gateway enforces the
actual model permission. An actual `gateway_forbidden` response displays
**AI Gateway access denied (HTTP 403)**, separately from application sign-in or
group denial. An activity indicator appears immediately, before the first reply.
Each completed user/assistant exchange is then appended as it arrives, with a
reply counter and waiting status. This is per-exchange delivery, not token-by-token
text generation; there is no user-authored topic. Cancel stops the browser request and signals
backend cancellation; an already-running generation can still incur charges.
No inference request is automatically retried.

`GET /configuration` derives selectable IDs/models from the same server
allowlists used by the POST endpoint. Optional `Gateway:IdentityLabels` supplies
display-only descriptions in client-ID array order; update those descriptions
when changing identities or their permissions. Labels do not grant access.
The browser uses only relative URLs, with no
JavaScript-accessible tokens or browser token storage. Model/error text is
rendered as text, never interpreted as HTML.

## Reusable NuGet client

[`AiGateway.Client`](src/AiGateway.Client/README.md) is a standalone .NET 10
DLL/NuGet package for one text inference call with a gateway URL, model and
prompt. Its overload selects an explicit user-assigned managed identity;
omitting the client ID uses only the signed-in Azure CLI context. The local
**Run Locally** mode uses that no-ID package overload with conversation history;
hosted execution remains explicit-UAMI-only and both modes retain ten exchanges.
See its README for local packing, installation, examples and endpoint/security
boundaries. Nothing is published to a package feed automatically.

## Python counterparts

Additive [Python client and web application](docs/python.md) projects live under
`src/ai_gateway_client_python` and `src/gateway_chat_api_python`. They use locally
built wheels, preserve the existing .NET implementations and share the canonical
dark frontend. See the Python guide for local installation, running on port 5171,
API usage and external platform-authentication requirements.

## Run

Install a stable .NET 10 SDK, then from the repository root:

```bash
pwsh -File scripts/pack-client.ps1
dotnet restore GatewayChat.slnx
dotnet run --project src/GatewayChat.Api --launch-profile http
```

The frontend and backend listen on `http://localhost:5170`. Local standalone
hosting has no Easy Auth; keep it on loopback. `GET /health` checks only that the
process is running; it does not test Azure authentication or inference.

The documented loopback launch profiles explicitly set
`LocalExecution__Enabled=true`. On that host, **Run Locally** is visible and
checked by default: the managed identity selector is hidden/disabled and the
browser sends `{ "model": "...", "runLocally": true }` with **no `clientId`
property**. The server calls the local NuGet package's no-client-ID overload,
using the Azure CLI account already signed in in the server's environment.
That account needs its own gateway/model role; `az login` does not impersonate
a UAMI. A gateway 403 names the CLI account separately from app sign-in failure.
No automatic login, account switch or authentication fallback is performed.

Uncheck **Run Locally** to restore explicit managed identity selection. A Mac
normally cannot acquire those identities. Local mode is rejected unless it is
explicitly enabled, both connection addresses and the HTTP host are loopback,
and no App Service `WEBSITE_HOSTNAME`, `WEBSITE_SITE_NAME` or
`WEBSITE_INSTANCE_ID` marker exists. The flag is not an authentication bypass:
do not enable/expose this developer server through a proxy or public interface.
Hosted mode does not show the checkbox and cannot accept a forged local-mode
request. Omitted ID without local mode, or any provided ID (even null) with local
mode, is invalid. The same-origin POST checks and two-run limiter cover both modes.

Local mode still makes ten sequential inference calls with history and a single
three-minute overall deadline. The package caps each reply at 1,024 output tokens
versus the hosted path's unchanged 256; repeated history also incurs input costs.
There are no automatic retries. Pressing Start can incur normal inference charges.
No live model request is made just by launching the app.

```bash
curl -i http://localhost:5170/conversations \
  -H 'Content-Type: application/json' \
  -d '{
    "runLocally": true,
    "model": "gpt-54-mini-deployment"
  }'
```

Allow more than three minutes in your HTTP client. The server stops a conversation
after three minutes, on caller cancellation, or at the first gateway failure.
It never retries an inference request.

## Managed identities and configuration

`src/GatewayChat.Api/appsettings.json` contains non-secret server-side configuration:

| Caller identity | Client ID | Authorized gateway model |
|---|---|---|
| `id-client-sandbox-astra-eus2-mx01` | `ed743ef9-033d-48b6-87b3-e40181f648d5` | `gpt-6-astra-deployment` |
| `id-client-sandbox-gpt54mini-eus2-mx01` | `193d2c86-05a2-41cd-abb2-4fef018ad248` | `gpt-54-mini-deployment` |

Both identities exist in `rg-client-sandbox-eus2-mx01`, East US 2. Each has
`AI Gateway Models User` scoped only to its matching alias on
`sandbox-ai-gateway-mx01`. GPT-5.4 mini reuses the existing Foundry deployment
`gpt-5.4-mini`; its gateway-facing name is `gpt-54-mini-deployment`.

The gateway SDK base URL is
`https://sandbox-ai-gateway-mx01.eastus2-01.ai.gateway.azure.com/default/models/openai/v1/`.
The backend POSTs to `chat/completions` with the selected model alias. It requests
the token scope `https://ai.gateway.azure.com/.default`.

For real calls, run this backend on an authorized Azure workload with **both**
user-assigned identities attached, managed-identity token issuance available,
and network access to the gateway. Select the appropriate identity via its client
ID. The application uses an explicit, reusable `ManagedIdentityCredential` per
configured client ID and puts that identity's bearer token on each individual
HTTP request. It does not attach identities or change Azure RBAC itself.

**Local `az login` does not impersonate a managed identity.** Managed-identity
mode intentionally has no `DefaultAzureCredential`, Azure CLI, developer-login,
system-assigned identity, or API-key fallback. Explicit local mode is separate,
uses only Azure CLI, and is unavailable on the hosted app. Without a supported managed-identity
host, token acquisition can take time before failing with a sanitized
`503 identity_unavailable`, or `504` if the conversation deadline expires first.
It cannot run as the selected identity just because a developer is signed in.
Local health and deterministic tests work without Azure credentials.

Use standard ASP.NET configuration overrides for another approved environment,
for example `Gateway__BaseUrl`, `Gateway__TokenScope`,
`Gateway__AllowedClientIds__0`, and `Gateway__AllowedModels__0`. When changing
arrays, replace the complete arrays in an environment-specific settings file so
old entries are not unintentionally retained. Endpoint and scope are trusted
server configuration, never request inputs. Use only HTTPS gateway endpoints.
Do not place tokens, API keys, client secrets, or credentials in settings files.

## Request and response contract

`POST /conversations` accepts an `application/json` object containing:

| Field | Requirement |
|---|---|
| `clientId` | One configured user-assigned managed identity client ID (GUID). |
| `model` | One configured, case-sensitive gateway model alias. |

These are validated independently. In particular, both cross-pairs are allowed
through to AI Gateway. Selecting the Astra client ID with the mini model, or vice
versa, should be denied by the gateway's alias-scoped RBAC, not by a local pairing
rule. Both permitted pairs and both cross-pair gateway denials were separately
verified on the deployed App Service; local fake tests alone do not establish live
RBAC behavior.

A successful `200` response has this shape (the actual transcript has 20 messages):

```json
{
  "clientId": "ed743ef9-033d-48b6-87b3-e40181f648d5",
  "model": "gpt-6-astra-deployment",
  "turns": 10,
  "messages": [
    { "role": "user", "content": "How should we start planning a small community vegetable garden?" },
    { "role": "assistant", "content": "..." }
  ]
}
```

If AI Gateway returns **403 on any turn**, the backend immediately stops and returns
**HTTP 403**, not a success response:

```json
{
  "error": {
    "code": "gateway_forbidden",
    "message": "AI Gateway denied access to the selected model."
  },
  "completedTurns": 0
}
```

`completedTurns` counts only complete model responses before failure. Partial
transcripts are not returned on error. Raw gateway errors, response headers,
internal diagnostics, prompts and tokens are not copied into errors or logs.

| Status | Meaning |
|---|---|
| `400` | Missing/malformed JSON or unconfigured client ID/model. |
| `401` | Gateway rejected the selected managed identity credential. |
| `403` | Actual gateway model authorization denial. |
| `413` | Request exceeds 4 KiB. |
| `415` | Request is not JSON. |
| `429` | Two conversations already running on this instance, or gateway throttling/quota. |
| `502` | Gateway transport failure, unexpected status, oversized/malformed response, refusal/tool call, or incomplete/truncated text. |
| `503` | Selected managed identity could not acquire a token. |
| `504` | Conversation deadline or upstream timeout. |

A disconnected caller cancels remaining work; no response is promised to a closed
connection. Other unexpected server failures use sanitized ASP.NET problem details.

### Progressive exchange endpoint

The frontend uses `POST /conversations/stream` with the same JSON request,
independent allowlists, identities, inference budget, deadline and shared
two-conversation limit. Before the first completed exchange, failures retain
their normal HTTP status and JSON body, including a real HTTP 403 for a
first-turn gateway denial.

After the first successful exchange, the response is HTTP 200
`application/x-ndjson`, with one flushed JSON record per line:

```json
{"type":"exchange","clientId":"...","model":"...","turn":1,"messages":[{"role":"user","content":"..."},{"role":"assistant","content":"..."}]}
{"type":"complete","turns":10}
```

The complete record occurs only after all ten exchange records. A later gateway
failure instead ends with an `error` record containing `status` and the normal
error body, including `completedTurns`. Once streaming has started, that status
is a **stream error status**, not a retroactive change to HTTP 200. The UI clearly
marks the run stopped and preserves earlier exchanges. A disconnected/truncated
stream without a completion record is never reported as success. The original
`POST /conversations` JSON contract is unchanged and still returns the actual HTTP
error status even for mid-conversation gateway denials.

In the App Service configuration, hosting authentication runs before this HTTP
pipeline: anonymous requests receive 401, and missing group/client authorization
can produce an ingress 403. Only a backend response containing
`error.code: gateway_forbidden` establishes that the selected identity's model
call was denied by AI Gateway, rather than by App Service.

## Sandbox security and cost boundaries

**Selecting a client ID is not user authorization.** Application code intentionally
has no end-user authentication; keep standalone/local runs on loopback or an
isolated trusted network. The App Service scaffold instead requires single-tenant
Entra authentication and membership in the existing `team-chat-users` security
group, with no anonymous application paths. Hosting authentication must be
configured and verified before publishing inference code.

An admitted group member can select either configured identity. This is an
identity-isolation demo, not per-user assignment of model privileges. Production
would additionally need appropriate user-to-model authorization, private networking
and usage controls. No cross-origin client or CORS policy is provided. The frontend and API share the
same protected origin. Browser POSTs must have the exact same `Origin` and, when
present, `Sec-Fetch-Site: same-origin`; cookie-bearing requests without an Origin
are rejected. This check is not a replacement for Easy Auth. Existing non-browser
bearer callers without cookies remain supported. An arbitrary Authorization
header does not bypass the origin check.

Each successful request makes exactly ten sequential inference calls with history,
at most 256 generated tokens per call (including reasoning tokens where applicable).
No tools or caller-supplied topics/history/generation settings are accepted.
Responses are read with a 32-KiB cap, assistant messages with a 4096-character cap.
Truncated or empty replies are treated as errors, not silently counted as turns.
Some models may need a higher reasoning budget; this demo fails explicitly rather
than automatically increasing spend. No inference retry, redirect following, or
cookie sharing is enabled. Azure Identity's own token acquisition retry policy is
independent of inference calls.

Two concurrent conversations per process are permitted with no waiting queue.
This is **not a spending cap** or a deployment-wide rate limit. Ten calls incur
normal model charges, and repeated or multi-instance requests can still accumulate
cost. Disconnecting cannot guarantee an already-running upstream generation is
unbilled. No deployments, token allocations, policies, or backend identities are
modified by this application.

The backend uses `HttpClient` directly for the small OpenAI-compatible exchange
instead of introducing Semantic Kernel orchestration: this preserves precise
status handling and keeps the demo's identity/error behavior visible.

## Tests

```bash
dotnet build GatewayChat.slnx --no-restore
dotnet test tests/GatewayChat.Api.Tests/GatewayChat.Api.Tests.csproj
node --test tests/frontend.test.mjs
```

MSTest integration tests run the real HTTP pipeline with injected fake token
acquisition and gateway HTTP handlers. They cover ten-response history, identity
selection, first/mid-conversation 403 propagation, cross-pair requests, input
validation, bounded bodies, upstream failures, cancellation, and concurrent token
isolation. They make no real model calls and do not prove live UAMI access.
Streaming tests prove the first exchange is available while the second inference
is still blocked, preserve first/later-denial semantics, and stop inference on
delivery failure. Dependency-free Node tests exercise the actual frontend script
with controlled DOM/fetch fixtures, including split UTF-8 chunks, progressive
rendering, immediate activity, missing completion, later denial, cancellation,
duplicate submission and oversized/malformed records.

On the authorized Azure host, test both permitted pairs for ten-response success
and both cross-pairs for a gateway `403`, using the same POST body shape above.
Do not use a developer token as evidence for a managed identity test.
