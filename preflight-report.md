# Adjacent Python App Service preflight

Date: 2026-12-07. Status: **validated; provisioning not yet executed**.

## Summary

Target: subscription `bb4b2781-6739-4fa1-994e-4ad6ce55c59c`, existing resource
group `rg-client-sandbox-eus2-mx01`, East US 2. Template:
`infra/python/main.bicep`; resource-group incremental scope.

The user explicitly accepted anonymous public HTTPS/model-usage exposure on
both apps. Outbound gateway authentication remains managed identity.
No new plan, Entra registration, service principal, login identity, database,
storage, network resource or role grant is planned.

## Tools executed

- Azure CLI 2.86.0; Bicep 0.49.2.
- Bicep compilation and ARM group template validation passed.
- Provider-level ARM what-if through `infra/python/preflight.py`: Succeeded.
- Required azure-validate workflow and core helper completed.
- Effective RG/inherited Azure Policy assignment query returned no assignments.
- 107 focused Python tests and 9 shared frontend tests passed.
- Both local wheels built; isolated dependency consistency check passed.

## What-if results

| Change | Resource |
|---|---|
| Create | `app-client-sandbox-teamchat-py-eus2-mx01` |
| Create | New Python app `config/authsettingsV2` |
| Create | New Python app SCM basic-publishing policy, disabled |
| Create | New Python app FTP basic-publishing policy, disabled |
| Modify | Existing .NET app `config/authsettingsV2`, exactly three switches below |
| Modify | Existing shared plan SKU F1 -> Standard S1, one worker |

Original app changes: `platform.enabled`: true -> false;
`globalValidation.requireAuthentication`: true -> false;
`globalValidation.unauthenticatedClientAction`:
`RedirectToLoginPage` -> `AllowAnonymous`.

No deletes, new plans, role assignments, registration changes, or identity
resource changes. New Python app attaches the two existing inference UAMIs;
the original app retains all three current UAMIs. Existing provider metadata,
callbacks and login identity are retained, though inbound authentication is off.

## Issues and limitations

- Discovery found the existing plan on **F1 Free**, not historical S1. After
  separate user cost approval, the revised preview upgrades that **one plan to
  Standard S1, capacity 1**. Current Linux retail East US 2 is $0.095/hour,
  approximately $69.35 per 730-hour month additional compute. Egress/model/tax
  charges are separate. One existing app becomes two sharing the same worker;
  upgrading may briefly recycle .NET. No second plan or autoscaling is created.
- Anonymous callers can repeatedly invoke allowlisted models and incur charges.
  Request/concurrency/output caps are not a cumulative spending limit.
- Bicep's catalog does not yet include current Web API `2026-08-01` types
  (BCP081 warnings); authoritative Provider validation succeeded.
- Runtime Python 3.14 is listed by App Service and recommended in current
  platform documentation. Actual Oryx dependency build/startup and streamed
  responses still require deployment verification.
- No live inference was performed for preflight; model billing and live
  authorization are not proved by deterministic tests.
- ZIP acceptance alone is not deployment completion. Read persisted build/
  deployment status and verify actual runtime before claiming success.

## Recommendations / approval

The user approved provisioning and the .NET auth disable, declined paid model
tests, and subsequently explicitly approved upgrading the existing shared plan
to S1 at the stated cost. The revised preview is four creates and two modifies.
Stop on any preview drift, unexpected resource/configuration write, dependency
or runtime incompatibility; do not silently change SKU/runtime or weaken SCM.
