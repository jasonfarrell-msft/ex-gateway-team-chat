# AiGateway.Client

A reusable .NET 10 DLL/NuGet package for **one text inference request per call**
to public Azure AI Gateway. No hardcoded topic, ten-turn loop, UI, hosting,
API key, or automatic retry. Reuse an `AiGatewayClient` instance and dispose it
when the application is finished.

## Install from a local package

Build from the repository root:

```bash
pwsh -File scripts/pack-client.ps1
dotnet add path/to/Consumer.csproj package AiGateway.Client --version 0.2.0 \
  --source "$PWD/artifacts/packages"
```

The output is `artifacts/packages/AiGateway.Client.0.2.0.nupkg`; the DLL is also
at `src/AiGateway.Client/bin/Release/net10.0/AiGateway.Client.dll`.
The helper builds the package and copies its restored SDK dependency archives
into the same local folder. The initial package build restores Azure.Identity
1.21.0 and its dependencies from your existing NuGet sources/cache; it does not
change those sources. The `.nupkg` contains the DLL, XML API docs
and this README. It is not published to any central/public/private feed.

The included [local consumer](../../examples/AiGateway.LocalConsumer) uses a real
`PackageReference`, not a `ProjectReference` or DLL `HintPath`:

```bash
pwsh -File scripts/pack-client.ps1
dotnet restore examples/AiGateway.LocalConsumer --force \
  --packages "$PWD/artifacts/consumer-cache" \
  --configfile examples/AiGateway.LocalConsumer/NuGet.Config
dotnet run --project examples/AiGateway.LocalConsumer --no-restore -- --help
```

Its project-scoped `NuGet.Config` clears inherited sources and uses **only**
the local `artifacts/packages` folder, including the copied SDK dependencies.
Consumer restore does not need a central feed. Nothing is uploaded; global
NuGet configuration is not changed. The isolated cache proves a central copy
cannot mask a missing local package. Rerun the helper and repeat restore after
changing the local package.
The consumer is deliberately outside the solution so solution builds/tests do
not require packing first. `--help` loads the packaged DLL without calling Azure.
To perform one real inference, supply URL, model, prompt and optional client ID:

```bash
dotnet run --project examples/AiGateway.LocalConsumer --no-restore -- \
  "https://sandbox-ai-gateway-mx01.eastus2-01.ai.gateway.azure.com/default/models/openai/v1/" \
  gpt-54-mini-deployment "Give one garden tip."
```

This last command uses the existing CLI identity and can incur inference charges.
Add the UAMI client ID as the final argument only on an authorized Azure host.

## Usage

```csharp
using AiGateway.Client;
using System.Net;

using var client = new AiGatewayClient();
var gateway = new Uri(
    "https://sandbox-ai-gateway-mx01.eastus2-01.ai.gateway.azure.com/default/models/openai/v1/");

// Uses only the currently signed-in Azure CLI account (az login).
// That user/service principal needs its OWN gateway model role assignment.
var local = await client.CompleteAsync(
    gateway, "gpt-54-mini-deployment", "Give one tip for a small garden.");
Console.WriteLine(local.Content);
Console.WriteLine(local.FinishReason); // "stop", or "length" if truncated

// Run on an Azure host with this UAMI attached. Never falls back to CLI.
try
{
    var hosted = await client.CompleteAsync(
        gateway, "gpt-6-astra-deployment", "Give one tip for a small garden.",
        clientId: "ed743ef9-033d-48b6-87b3-e40181f648d5",
        cancellationToken: CancellationToken.None);
    Console.WriteLine(hosted.Content);
}
catch (AiGatewayException error) when (error.StatusCode == HttpStatusCode.Forbidden)
{
    Console.WriteLine("AI Gateway denied this identity access to this model.");
}
```

These are alternative authentication modes, not a local-to-hosted fallback loop.
The IDs/URL above are nonsecret sandbox examples, not permissions or credentials.

### Public API

```csharp
Task<AiGatewayCompletion> CompleteAsync(
    Uri gatewayUrl, string model, string prompt,
    CancellationToken cancellationToken = default);

Task<AiGatewayCompletion> CompleteAsync(
    Uri gatewayUrl, string model, string prompt, string clientId,
    CancellationToken cancellationToken = default);
```

`AiGatewayCompletion` exposes `Content` and `FinishReason`. Tool calls, refusals,
multimodal content, multiple choices and malformed/empty responses are not
silently treated as successful text. A `length` result preserves partial text;
callers must inspect the finish reason rather than assume it is complete.

Both authentication modes also accept `IReadOnlyList<AiGatewayMessage>` in place
of `prompt`. This preserves caller-managed history without turning it into a
single flattened prompt. Supply 1-64 messages with `system`, `user` or `assistant`
roles, nonblank content, at most 65,536 total UTF-8 content bytes, and a final
`user` message. Ordering beyond the final role is the caller's responsibility.
The library snapshots the list before acquisition/sending; it does not keep
conversation state or orchestrate extra calls:

```csharp
var history = new[]
{
    new AiGatewayMessage("system", "Give short, practical answers."),
    new AiGatewayMessage("user", "How do I start a garden?"),
    new AiGatewayMessage("assistant", "Choose a sunny location."),
    new AiGatewayMessage("user", "What should I check next?")
};
var next = await client.CompleteAsync(gateway, "gpt-54-mini-deployment", history);
```

## Authentication boundaries

- **Omit client ID:** only `AzureCliCredential`, using the Azure CLI account and
  tenant already selected by the caller. The package does not run login, switch
  accounts/subscriptions, use environment credentials, system identity, VS Code
  or interactive browser fallbacks. CLI token acquisition has a 10-second process
  timeout. A gateway 403 means the current principal lacks access; the package
  does not add roles or impersonate an attached identity.
- **Supply client ID:** only `ManagedIdentityCredential` for that exact nonempty
  client-ID GUID. The UAMI must be attached to a supported Azure execution host
  and authorized for the requested model. This does **not** make a UAMI available
  on a developer Mac. Null/empty/invalid explicit IDs are errors, never a request
  to use CLI. Credentials are reused and tokens requested per inference call;
  Azure.Identity handles its own token caching.
- Both modes request only `https://ai.gateway.azure.com/.default`. The scope is
  not derived from caller input. No keys or credentials are stored in the package,
  configuration, examples, browser storage or logs.
- This library does not implement App Service Easy Auth, application user/group
  authorization, tenant policy, a model allowlist or application rate limiting.
  Keep those responsibilities at the application boundary. The existing demo
  app keeps explicit UAMIs for hosted execution. Its separately opted-in,
  loopback-only **Run Locally** mode uses this package's no-ID history overload;
  that mode does not exist on App Service.

## Endpoints and safety

Pass a **trusted** gateway URL copied from your own Azure configuration, never
an arbitrary URL submitted by an untrusted user. HTTPS on port 443 and a DNS
hostname ending in `.ai.gateway.azure.com` are required. The package supports
the public Azure cloud only, not custom domains or sovereign-cloud endpoints.
The hostname restriction is defense in depth, not proof you own that gateway.
Bearer credentials and prompt data will be sent to the selected trusted gateway.

Supported paths end in `/models/openai/v1` (with or without trailing slash), or
the full `/models/openai/v1/chat/completions` route. The workspace prefix is
preserved. Query strings, fragments, embedded credentials and other routes are
rejected **before** token acquisition. Redirects and cookies are disabled.
There is no HTTP test/insecure-production exception.

The model alias is caller-provided (1-128 characters, no control characters).
The prompt must be nonblank and at most 65,536 UTF-8 bytes. Every request sends
`max_completion_tokens: 1024`, limiting billable output generation independently
of the one-MiB response-body limit. There are no automatic inference retries.
Prompt processing and a call already in flight can still be billed after
cancellation or timeout; these limits are not a spending guarantee.

The total token acquisition + HTTP + body-read deadline is two minutes, shortened
by the caller's cancellation token. Cancellation/deadline expiry propagates as
`OperationCanceledException`; use the caller token to distinguish caller
cancellation. SDK authentication failures and HTTP/network/stream exceptions
propagate normally. `AiGatewayException` sanitizes upstream HTTP failures and
invalid JSON/text responses without returning raw response bodies:

| ErrorCode | StatusCode | Meaning |
|---|---|---|
| `gateway_forbidden` | 403 | Actual gateway model-access denial |
| `gateway_http_error` | Actual non-2xx, including 401, 429, 3xx, 5xx | Caller can inspect status; no retries |
| `invalid_gateway_response` | Actual 2xx | Body is oversized, malformed or unsupported |

Model output remains untrusted text. Render it as text, not executable HTML.
The package adds no logging; callers should not log tokens, sensitive prompts
or raw SDK authentication diagnostics.

## Verify

```bash
dotnet test tests/AiGateway.Client.Tests
pwsh -File scripts/pack-client.ps1
```

Tests use fake credentials/transports and do not call Azure or incur inference
charges. Managed-identity execution requires verification on an authorized Azure
host; a local package build is not evidence that a UAMI is usable from a laptop.
