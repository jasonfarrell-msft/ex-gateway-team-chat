# Adjacent Python sandbox

This deployment is separate from the historical protected .NET bootstrap.
Do not run `infra/deploy.ps1` to apply it.

The user explicitly selected **anonymous public HTTPS on both apps**, accepting
that anyone can invoke the allowlisted models through the attached inference
identities and incur charges. This removes inbound Entra/group checks, not
managed-identity authentication to AI Gateway. Same-origin browser checks are
not authorization and do not stop direct API callers.

## Exact intended changes

- Add `app-client-sandbox-teamchat-py-eus2-mx01` in existing
  `rg-client-sandbox-eus2-mx01`, East US 2, using the existing Linux
  `asp-client-sandbox-teamchat-eus2-mx01` plan.
- Raw discovery found that plan on F1 Free, not historical S1. The user then
  approved upgrading this **one existing shared plan to S1, capacity 1**:
  $0.095/hour retail, about $69.35 per 730-hour month additional compute.
  No second plan or autoscaling is created. Both apps share the worker;
  upgrading may briefly recycle .NET. Model/egress/tax charges are separate.
- Python 3.14, one Uvicorn ASGI worker on port 8000, proxy-header rewriting off.
  Build automation installs the two locally built pure-Python wheels and their
  pinned dependencies on Linux. Wheels stay in a private deployment ZIP;
  no public/private package feed receives an upload. Always On remains off;
  no unrelated original app settings are changed.
- Attach only the existing Astra and Mini inference UAMIs to the new app.
  Their exact gateway/model assignments remain unchanged.
- Disable inbound Easy Auth on the new app. On the existing .NET app change
  only `platform.enabled=false`, `globalValidation.requireAuthentication=false`,
  and `globalValidation.unauthenticatedClientAction=AllowAnonymous`, retaining
  the rest of the captured provider configuration.
- Keep HTTPS only, TLS >=1.2, SCM/FTP basic publishing disabled. SCM retains
  Entra deployment RBAC even though application routes are anonymous.
- Keep hosted local CLI mode disabled and request/concurrency/response bounds.
- Do not delete or modify the original Entra registration, callbacks,
  federated credentials, login identity, inference UAMIs, or their role grants.
- No new plan, database, storage, network, Entra registration, SP, or login UAMI.
  The sole hosting-plan change is the approved F1-to-S1 SKU upgrade.

## Read-only preflight

```bash
az bicep build --file infra/python/main.bicep --outfile artifacts/python/azure/main.json
python3 infra/python/preflight.py
```

The runner checks the actual subscription/tenant/F1 plan and original HTTPS/SCM
state, hashes original settings/configuration, captures nonsecret auth/role
metadata, and performs Provider-level ARM what-if. It rejects resource changes
outside the new app's four resources, existing plan SKU and original app's auth configuration,
deletions, and indeterminate deployment changes. Generated evidence is under
ignored `artifacts/python/azure`. Do not provision if that evidence has changed
since approval or if the new app already exists with unknown ownership.

Preflight does **not** create an application or change Azure settings.
Provisioning requires a separate approval covering this inventory and its
public model-charge exposure.

## Build private code artifact

After committing all intended source:

```bash
python3 scripts/package-python-app.py
```

The ZIP contains only the two first-party wheels, a root requirements file
pointing at those wheels, and a source-revision/SHA256 manifest. The App Service
Linux build restores declared dependencies; do not copy a macOS virtualenv or
native dependency wheels. Existing .NET code/runtime are not deployed.

The user-facing deployment result must distinguish persisted ARM/SCM success
from runtime warmup, verify anonymous health/assets and local-mode rejection,
and report actual streaming checks and any unperformed model/browser checks.
Do not infer success from ZIP acceptance or retry an uncertain mutation blindly.
