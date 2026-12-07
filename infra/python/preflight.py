"""Read-only, fail-closed preview of the adjacent Python app and approved auth change."""

import copy
import hashlib
import json
from pathlib import Path
import subprocess

ROOT = Path(__file__).resolve().parents[2]
SUBSCRIPTION = "bb4b2781-6739-4fa1-994e-4ad6ce55c59c"
TENANT = "e90bd921-0e00-4e6f-b87c-713670ee27bf"
GROUP = "rg-client-sandbox-eus2-mx01"
PLAN = "asp-client-sandbox-teamchat-eus2-mx01"
DOTNET = "app-client-sandbox-teamchat-eus2-mx01"
PYTHON = "app-client-sandbox-teamchat-py-eus2-mx01"
BASE = f"/subscriptions/{SUBSCRIPTION}/resourceGroups/{GROUP}"
API = "2026-08-01"
OUT = ROOT / "artifacts" / "python" / "azure"


def az(*arguments):
    result = subprocess.run(
        ["az", *arguments, "--only-show-errors", "-o", "json"],
        text=True, capture_output=True, check=False,
    )
    if result.returncode:
        raise RuntimeError(f"Azure read/preflight command failed: {arguments[:3]!r}: {result.stderr.strip()}")
    return json.loads(result.stdout)


def rest(path, method="get"):
    return az("rest", "--method", method, "--url", f"https://management.azure.com{path}?api-version={API}")


def digest(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


def anonymous_auth(properties):
    anonymous = copy.deepcopy(properties)
    anonymous.setdefault("platform", {})["enabled"] = False
    anonymous.setdefault("globalValidation", {})["requireAuthentication"] = False
    anonymous["globalValidation"]["unauthenticatedClientAction"] = "AllowAnonymous"
    return anonymous


def snapshot():
    account = az("account", "show")
    if account["id"] != SUBSCRIPTION or account["tenantId"] != TENANT:
        raise RuntimeError("Azure subscription/tenant differs from approved context.")
    plan = rest(f"{BASE}/providers/Microsoft.Web/serverfarms/{PLAN}")
    if plan["sku"]["name"] != "F1" or not plan["properties"]["reserved"]:
        raise RuntimeError("Approved existing Linux F1 plan changed; stop for approval.")
    sites = rest(f"{BASE}/providers/Microsoft.Web/sites")["value"]
    if any(site["name"] == PYTHON for site in sites):
        raise RuntimeError("Proposed Python app already exists. Inspect ownership/state before retrying.")
    app_path = f"{BASE}/providers/Microsoft.Web/sites/{DOTNET}"
    app = rest(app_path)
    if app["properties"]["serverFarmId"].lower() != plan["id"].lower():
        raise RuntimeError("Original app no longer uses the approved plan.")
    config = rest(app_path + "/config/web")
    settings = rest(app_path + "/config/appsettings/list", method="post")
    auth = rest(app_path + "/config/authsettingsV2")
    policies = {name: rest(app_path + "/basicPublishingCredentialsPolicies/" + name)["properties"]
                for name in ("scm", "ftp")}
    if not app["properties"]["httpsOnly"] or any(policy["allow"] for policy in policies.values()):
        raise RuntimeError("Original HTTPS/publishing safety baseline drifted.")
    role_records = []
    for identity in ("d890ff33-3e8a-412a-8058-75fc3d2fa4da", "84c9abb3-6cc2-40be-be31-cc12e54db3cb"):
        roles = az(
            "role", "assignment", "list", "--assignee-object-id", identity, "--all",
            "--fill-principal-name", "false", "--fill-role-definition-name", "false",
        )
        role_records.extend(
            {"principalId": role["principalId"], "roleDefinitionId": role["roleDefinitionId"],
             "scope": role["scope"]} for role in roles
        )
    registration = az("ad", "app", "show", "--id", "3ff92191-72e0-4968-88bd-270da1b58c6f")
    baseline = {
        "plan": plan, "dotnetIdentity": app["identity"], "dotnetState": app["properties"]["state"],
        "dotnetConfigHash": digest(config["properties"]),
        "dotnetSettingsHash": digest(settings["properties"]),
        "dotnetAuthProperties": auth["properties"], "dotnetPublishing": policies,
        "registrationHash": digest(registration),
        "inferenceRoles": sorted(role_records, key=lambda role: (role["principalId"], role["scope"])),
        "appsBefore": [site["name"] for site in sites],
    }
    return baseline, anonymous_auth(auth["properties"])


def validate_changes(preview):
    if preview.get("status") != "Succeeded" or preview.get("error") or preview.get("potentialChanges"):
        raise RuntimeError("What-if is failed or indeterminate; stop before provisioning.")
    allowed = {
        f"{BASE}/providers/Microsoft.Web/serverfarms/{PLAN}".lower(),
        f"{BASE}/providers/Microsoft.Web/sites/{PYTHON}".lower(),
        f"{BASE}/providers/Microsoft.Web/sites/{PYTHON}/config/authsettingsV2".lower(),
        f"{BASE}/providers/Microsoft.Web/sites/{PYTHON}/basicPublishingCredentialsPolicies/scm".lower(),
        f"{BASE}/providers/Microsoft.Web/sites/{PYTHON}/basicPublishingCredentialsPolicies/ftp".lower(),
        f"{BASE}/providers/Microsoft.Web/sites/{DOTNET}/config/authsettingsV2".lower(),
    }
    for change in preview.get("changes", ()):
        if change["changeType"] in ("NoChange", "Ignore"):
            continue
        if change["resourceId"].lower() not in allowed or change["changeType"] in ("Delete", "Deploy"):
            raise RuntimeError(f"Unexpected what-if change: {change['changeType']} {change['resourceId']}")
        if change["resourceId"].lower().endswith(f"/{DOTNET}/config/authsettingsV2".lower()):
            paths = {delta["path"] for delta in change.get("delta", ())}
            if not paths or not paths <= {
                "properties.platform.enabled",
                "properties.globalValidation.requireAuthentication",
                "properties.globalValidation.unauthenticatedClientAction",
            }:
                raise RuntimeError("Original app auth preview changed more than the three approved switches.")
        if change["resourceId"].lower().endswith(f"/serverfarms/{PLAN}".lower()):
            if change["changeType"] != "Modify" or any(
                not (delta["path"] == "sku" or delta["path"].startswith("sku."))
                for delta in change.get("delta", ())
            ):
                raise RuntimeError("Existing plan preview changed beyond the approved S1 SKU.")


def main():
    OUT.mkdir(parents=True, exist_ok=True)
    baseline, anonymous = snapshot()
    parameters = {
        "$schema": "https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#",
        "contentVersion": "1.0.0.0",
        "parameters": {
            "dotnetAnonymousAuthProperties": {"value": anonymous},
            "existingPlanTags": {"value": baseline["plan"].get("tags", {})},
        },
    }
    (OUT / "baseline.json").write_text(json.dumps(baseline, indent=2) + "\n", encoding="utf-8")
    params = OUT / "parameters.json"
    params.write_text(json.dumps(parameters, indent=2) + "\n", encoding="utf-8")
    preview = az(
        "deployment", "group", "what-if", "--resource-group", GROUP,
        "--subscription", SUBSCRIPTION, "--template-file", str(Path(__file__).with_name("main.bicep")),
        "--parameters", str(params), "--validation-level", "Provider", "--result-format", "FullResourcePayloads",
        "--no-pretty-print",
    )
    (OUT / "what-if.json").write_text(json.dumps(preview, indent=2) + "\n", encoding="utf-8")
    validate_changes(preview)
    print(json.dumps({
        "subscription": SUBSCRIPTION, "resourceGroup": GROUP, "sku": baseline["plan"]["sku"],
        "changes": [{"type": c["changeType"], "id": c["resourceId"],
                     "delta": c.get("delta", [])} for c in preview.get("changes", [])
                    if c["changeType"] not in ("NoChange", "Ignore")],
        "provisioning": "NOT EXECUTED; separate approval required",
    }, indent=2))


if __name__ == "__main__":
    main()
