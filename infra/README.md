# Standard App Service deployment

> **Historical protected configuration:** On 2026-12-07 the user approved an
> [adjacent Python deployment](python/README.md) with anonymous public HTTPS on
> both apps and accepted model-usage exposure. That separate template disables
> only the original app's inbound Easy Auth switches, preserves all identities/
> registrations/gateway roles. Discovery found **F1 Free**; the user subsequently
> approved upgrading that one shared plan back to **Standard S1, one worker**.
> The sign-in/group requirements below describe the earlier protected setup,
> not the newly approved anonymous sandbox policy. Never reapply this bootstrap
> to update either app.

This scaffold targets subscription `TSJasonFarrell-Sub`
(`bb4b2781-6739-4fa1-994e-4ad6ce55c59c`), the existing resource group
`rg-client-sandbox-eus2-mx01`, East US 2. It creates one Linux Standard S1 plan
`asp-client-sandbox-teamchat-eus2-mx01` and .NET 10 app
`app-client-sandbox-teamchat-eus2-mx01`. The resource group and existing gateway,
model deployments, identities and runtime role assignments are not modified.

**Scaffolding approval is not deployment approval.** Do not run `-Deploy` until
the separate resource/cost/permission approval is granted.

## Provisioned sandbox

Deployed on 2026-12-02 after both approvals:

| Item | Actual value |
|---|---|
| API base URL | `https://app-client-sandbox-teamchat-eus2-mx01.azurewebsites.net` |
| API application/client ID | `3ff92191-72e0-4968-88bd-270da1b58c6f` |
| API application object ID | `860a8ba5-beac-432d-9406-5d9692026aa0` |
| API service-principal ID | `6dec73e2-2c86-4690-ad88-d12b982ecf08` |
| Delegated scope | `api://3ff92191-72e0-4968-88bd-270da1b58c6f/user_impersonation` |
| Scope ID | `69af18af-42cf-44b5-9117-8035a24f7306` |
| Required group | `team-chat-users` (`59f85f75-618c-4a8a-acc1-13129d5b9ebe`) |

These are public identifiers, not credentials. The app has both existing UAMIs
attached. The protected health endpoint returned 401 anonymously and 200 with
`{"status":"ready"}` for the legitimate group-member Azure CLI bearer token.

The same authorized caller exercised all four selections:

| Selected identity | Selected model | Observed result | Duration |
|---|---|---|---|
| Astra UAMI | `gpt-6-astra-deployment` | HTTP 200; 10 assistant responses, 20 messages | 40.25 s |
| Mini UAMI | `gpt-54-mini-deployment` | HTTP 200; 10 assistant responses, 20 messages | 25.91 s |
| Astra UAMI | `gpt-54-mini-deployment` | HTTP 403; `gateway_forbidden`, 0 completed turns | 59.03 s |
| Mini UAMI | `gpt-6-astra-deployment` | HTTP 403; `gateway_forbidden`, 0 completed turns | 4.51 s |

The two denials came from the backend's gateway-response path, not ingress.
These are point-in-time observations, not latency guarantees. No model budget,
deployment, gateway role or quota was changed. A legitimate nonmember,
missing-group or group-overage token was not available, so those negative cases
remain unverified. These observations preceded the separately approved
[same-origin browser sign-in configuration](#browser-sign-in).

**Deployment-tool caveat:** the initial synchronous Azure CLI startup monitor
eventually returned an error, despite OneDeploy reporting the ZIP complete,
active and successful (deployment ID `7793d454-1688-4cea-ab2d-25a3062e79a7`).
Platform logs show an initial startup failure before the ZIP arrived, followed
by successful startup probes. Fresh protected health and hosting/authentication
readbacks still passed after the CLI error. The exact monitor failure cause is
not established. Inspect actual deployment records and protected application
health before retrying; do not blindly republish or weaken authentication.

## Validate and deploy

**The Bicep template and `deploy.ps1 -Deploy` describe the original bearer-only
bootstrap, not the subsequent browser-login migration.** Their original strict
guards intentionally reject the browser-enabled state. Do not bypass them or
apply the baseline template directly: that would remove the login identity and
restore bearer-only authentication. Frontend updates must be code-only ZIP
deployments that preserve the existing hosting/authentication settings.

Requirements: Azure CLI supporting Entra-authenticated ZIP deployment (2.48.1+),
Bicep, PowerShell 7, .NET 10 SDK and restored solution dependencies. The signed-in
operator must have the approved subscription/tenant, resource deployment and
managed-identity attachment permissions, and permission to create the Entra
application/service principal. The runner does not change the default subscription.

From the repository root, syntax validation only:

```powershell
pwsh -NoProfile -File infra/deploy.ps1
```

After **separate deployment approval**:

```powershell
pwsh -NoProfile -File infra/deploy.ps1 -Deploy
```

The runner creates/reuses an exactly scoped, session-tagged, single-tenant API
registration and enterprise application. It exposes `user_impersonation`,
preauthorizes the Azure CLI public client for that delegated permission, and
requests v2 security-group claims. There are no passwords, certificates, browser
redirects, implicit grants or token storage. CLI preauthorization is an explicit
permission change; it is not permission to bypass group membership.

The API registration's real client ID is supplied to Bicep in memory, not as a
placeholder committed in parameters. The scaffold uses ARM JSON parameters
(`main.parameters.json`), rather than the initially described `.bicepparam`.
Existing mismatched or unowned registrations/hosting resources fail closed;
the runner does not overwrite unknown resources or change group memberships.
Failures can leave partially created resources; inspect and reconcile them before
retrying. No automatic rollback or deletion is performed.

The runner performs subscription-scope ARM what-if and rejects deletions or
changes outside the approved app, plan and nested deployment record. It reads
back authentication, hosting, identity attachments and disabled publishing
credentials before publishing any application code. It publishes only the API
as portable framework-dependent .NET 10 output, ZIPs application files at archive
root, then deploys through Entra-authorized SCM. No Oryx/root build or publishing
profile is used. Temporary publish output is removed from the ignored session
artifact directory. The initial empty-site interval must contain no inference code.

## Required user authentication

Easy Auth protects **all application paths**, including `/health`. An API caller
must present a token for the exact API audience/tenant, obtained through the
initially allowed Azure CLI client, with group claim
`59f85f75-618c-4a8a-acc1-13129d5b9ebe` (`team-chat-users`). Unauthenticated requests initially received 401; the browser-enabled
configuration redirects to Microsoft sign-in. A valid user lacking required
authorization must not reach the API.
Missing or overage group claims are not bypassed; JWTs support up to 200 groups.
No Graph membership lookup is implemented. Actual nonmember/overage enforcement
requires legitimate runtime evidence and must not be inferred from this file.

The runner prints the non-secret API client ID and delegated scope. A group
member can request that scope using the approved native client, for example
`az account get-access-token --scope api://<api-client-id>/user_impersonation`.
**Capture its output in memory; do not print, save, paste or commit the token.**
New interactive consent or Conditional Access may require user action. Group
membership does not by itself guarantee token acquisition.

The same-origin frontend now uses Easy Auth's server-directed login and platform
session cookie; it does not acquire delegated tokens in JavaScript. No CORS
allowance or separate browser client registration is needed.

Group members may select either existing caller UAMI. This is intentionally not
per-user identity assignment: the selected UAMI controls AI Gateway model access.
The backend still has no developer-token fallback. SCM is a separate Entra
deployment-RBAC boundary, not protected by the application group. Both SCM/FTP
basic publishing and FTP are disabled, and application/SCM TLS minimum is 1.2.
This sandbox uses public HTTPS with Entra authorization, not private networking.

Platform Health Check is not configured; verify the protected `/health` endpoint
with an authorized member token. The existing 180-second conversation deadline
is below the approximately 240-second Linux App Service frontend timeout, but
ten successful responses are not guaranteed. Do not silently increase inference
budgets to resolve truncation or latency.

## Browser sign-in

The user separately approved forced Microsoft sign-in, membership in the existing
`team-chat-users` group, and these bounded secretless identity changes:

| Setting | Browser configuration |
|---|---|
| Existing single-tenant registration | `3ff92191-72e0-4968-88bd-270da1b58c6f`, unchanged |
| Dedicated sign-in UAMI | `id-client-sandbox-teamchat-login-eus2-mx01` |
| Sign-in UAMI client ID | `42c7f0cc-d4b4-404f-968c-b2be28d0772e` |
| Federation | Existing registration trusts only this identity's principal via `api://AzureADTokenExchange` |
| Web callback | `https://app-client-sandbox-teamchat-eus2-mx01.azurewebsites.net/.auth/login/aad/callback` |
| Easy Auth credential setting | Slot-sticky `OVERRIDE_USE_MI_FIC_ASSERTION_CLIENTID`, value is the sign-in UAMI client ID, not a secret |
| Provider `registration.clientSecretSettingName` | `OVERRIDE_USE_MI_FIC_ASSERTION_CLIENTID` |
| Unauthenticated action / provider alias | `RedirectToLoginPage` / `aad` |
| Allowed clients | Original Azure CLI client plus this registration's own client ID |
| Login scopes | `openid profile email` only |
| Entra ID-token hybrid flag | Enabled for Easy Auth's `code id_token` flow; implicit **access tokens remain disabled** |
| Token store / anonymous exclusions | Disabled / none |
| Easy Auth cookie-POST trusted redirect origin | Only `https://app-client-sandbox-teamchat-eus2-mx01.azurewebsites.net` |

This follows Microsoft's
[managed identity instead of a secret](https://learn.microsoft.com/azure/app-service/configure-authentication-provider-aad#use-a-managed-identity-instead-of-a-secret)
pattern. The dedicated identity has no gateway RBAC or Graph permissions and is
attached only to this App Service. The existing model-calling identities, model
RBAC, API audiences, tenant issuer, required group, publishing restrictions, TLS,
and S1 plan are not changed. The new managed identity has no additional hosting
charge. A sign-in session cookie is still a browser credential, even though no
provider tokens are exposed to JavaScript or saved in browser storage.

All pages, static assets, `/configuration`, `/health` and `/conversations` remain
behind Easy Auth. Requests with missing/overage group claims are not exempted.
The explicit sign-in endpoint is `/.auth/login/aad`; sign-out is `/.auth/logout`.
Configuration readback is not proof of successful login or nonmember rejection;
the live verification record below must distinguish observed behavior from
pending human sign-in tests.

The application sends `Referrer-Policy: same-origin`, and Easy Auth's
`login.allowedExternalRedirectUrls` contains **only this application's exact
own HTTPS origin**. Its cookie-POST CSRF check evaluates this trust list separately
from user/group authorization. The list originally being empty rejected real
browser POSTs even though protected GETs and bearer API calls worked. Changing
the referrer policy alone did not resolve that failure; the user reported working
conversations after the exact-own-origin addition. No third-party redirect
destination or CORS origin was added. This follows Microsoft's
[documented cookie-POST mitigation](https://learn.microsoft.com/azure/app-service/overview-authentication-authorization#mitigation-of-cross-site-request-forgery).
Protected bearer-only checks do not exercise that middleware path. The app separately rejects
cross-origin browser POSTs and never treats an arbitrary Authorization header
as an origin-check bypass.

For code-only updates, publish the .NET project in Release mode with
`--self-contained false -p:UseAppHost=false`, ZIP the publish directory contents
at archive root, and use Entra-authorized `az webapp deploy --type zip --clean true
--restart true --async true --track-status false`. Before and after upload, check
the complete group-restricted Easy Auth policy, all three attached identities,
the unchanged inference configuration, HTTPS/TLS, and disabled SCM/FTP basic
publishing. Do not change settings to resolve a deployment monitor error.
Observe the persisted successful deployment record and protected health.

## Required live verification

On 2026-12-03 UTC, the frontend ZIP deployment completed successfully and protected
`/`, `/app.js`, `/configuration`, and `/health` returned 200 to the admitted
Azure CLI bearer caller. Anonymous navigation reached Microsoft's
`code id_token` sign-in flow. The user completed browser sign-in and the
protected UI and selection metadata loaded in Edge.

The post-frontend bearer-token matrix again returned:

| Selected identity | Selected model | Observed result | Duration |
|---|---|---|---|
| Astra UAMI | `gpt-6-astra-deployment` | 200, ten replies / twenty messages | 56.78 s |
| Astra UAMI | `gpt-54-mini-deployment` | 403, `gateway_forbidden`, zero completed turns | 1.49 s |
| Mini UAMI | `gpt-6-astra-deployment` | 403, `gateway_forbidden`, zero completed turns | 0.72 s |
| Mini UAMI | `gpt-54-mini-deployment` | 200, ten replies / twenty messages | 20.87 s |

These are API/bearer observations, not proof of the browser cookie-POST path.
The user's first browser Astra/Astra POST received an ingress 403. The
`same-origin` referrer compatibility fix was deployed as
`0b993178-000e-44be-bdc9-e058fb329b31` but did not by itself resolve the user's
failure. After the reviewed exact-own-origin trust-list addition, the user
reported that browser conversations were working. One intervening browser 500
was reported during diagnosis; its exact cause was not established, and the
bounded warning logs did not contain a matching application exception.
Do not classify the original 403 as an expected model RBAC denial.
The persisted runtime roles were independently read back: each inference
principal has `AI Gateway Models User` on its own alias only, with no broader
assignment shown. The dedicated sign-in identity is not in the application's
inference client-ID allowlist.

Controlled browser UI checks with mocked responses verified exact independent
client-ID/model request fields, twenty role-labeled messages on ten-turn
success, literal rendering of HTML-like model text, gateway versus ingress 403,
gateway versus application 401, incomplete-transcript rejection, network
failure, disabled duplicate submission, and cancellation. These do not replace
real hosted browser authorization tests. Legitimate nonmember and group-overage
runtime cases remain unverified.

The progressive frontend was subsequently deployed successfully as
`85554d52-45d1-4ffd-ab31-fa67d12d9fbf`. Live authenticated NDJSON reads observed
individual exchanges arriving before the final exchange, not one buffered
transcript at the end:

| Selected identity/model | First reply | Tenth reply | Result |
|---|---|---|---|
| Astra / Astra | 35.18 s | 54.87 s | 200, ten exchange records and explicit completion |
| Mini / Mini | 2.15 s | 19.86 s | 200, ten exchange records and explicit completion |
| Astra / Mini | N/A | N/A | Actual HTTP 403, `gateway_forbidden`, zero completed turns |
| Mini / Astra | N/A | N/A | Actual HTTP 403, `gateway_forbidden`, zero completed turns |

These are point-in-time bearer-authenticated wire timings, not browser-session
timing guarantees. The actual signed-in Edge UI was also observed showing
**AI Gateway access denied (HTTP 403)** for Astra / Mini, distinctly from the
earlier ingress denial. The user had separately confirmed successful browser
conversations before the progressive-delivery update. The new immediate activity,
incremental DOM updates, UTF-8 boundary handling and partial-stream failures are
covered by five frontend-script tests, alongside 43 .NET integration/service
tests. Temporary warning/filesystem diagnostics used during the 403 investigation
are restored to their original disabled state after verification.

Using one valid group-member API bearer token, first establish protected health
200 and an anonymous sign-in challenge. Then execute:

| Selected identity | Selected model | Required observed result |
|---|---|---|
| Astra UAMI | `gpt-6-astra-deployment` | 200, ten model responses |
| Mini UAMI | `gpt-54-mini-deployment` | 200, ten model responses |
| Astra UAMI | `gpt-54-mini-deployment` | 403, backend `gateway_forbidden` |
| Mini UAMI | `gpt-6-astra-deployment` | 403, backend `gateway_forbidden` |

An ingress 403 is **not** evidence of gateway denial. Validate the backend error
shape and use the same authorized API caller for all pairs. Deterministic local
tests do not establish this hosted matrix; the provisioned-sandbox section records
the separately observed hosted results.

## Cost and cleanup

Live Linux Standard S1 retail estimate: **USD 0.095/hour**, approximately
**USD 69.35/month** at 730 hours for one worker. Existing gateway/model usage,
bandwidth, taxes and discounts are excluded. This is not a spending cap.
Stopping the app does not stop dedicated-plan billing.

After separately approving cleanup, delete only this app and its dedicated plan
(only if no other apps use it), then its specifically identified API application
and service principal. Preserve the existing resource group, gateway, Foundry
models, caller identities, group and model-role assignments. No cleanup command
should delete the resource group.
