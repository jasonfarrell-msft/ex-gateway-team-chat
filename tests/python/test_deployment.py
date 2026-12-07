import copy
import importlib.util
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("python_preflight", ROOT / "infra/python/preflight.py")
PREFLIGHT = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(PREFLIGHT)


def test_anonymous_auth_changes_only_the_three_approved_properties():
    original = {
        "platform": {"enabled": True, "runtimeVersion": "~1"},
        "globalValidation": {
            "requireAuthentication": True, "unauthenticatedClientAction": "RedirectToLoginPage",
            "redirectToProvider": "aad", "excludedPaths": [],
        },
        "identityProviders": {"azureActiveDirectory": {"registration": {"clientId": "preserve"}}},
        "login": {"allowedExternalRedirectUrls": ["https://original.example"]},
    }
    before = copy.deepcopy(original)
    result = PREFLIGHT.anonymous_auth(original)
    assert original == before
    result["platform"]["enabled"] = True
    result["globalValidation"]["requireAuthentication"] = True
    result["globalValidation"]["unauthenticatedClientAction"] = "RedirectToLoginPage"
    assert result == original


@pytest.mark.parametrize("kind,resource,delta", [
    ("Delete", PREFLIGHT.PYTHON, []), ("Deploy", PREFLIGHT.PYTHON, []),
    ("Create", "unapproved-app", []),
    ("Modify", PREFLIGHT.DOTNET + "/config/authsettingsV2", [{"path": "properties.identityProviders"}]),
])
def test_preview_rejects_unapproved_or_indeterminate_changes(kind, resource, delta):
    with pytest.raises(RuntimeError):
        PREFLIGHT.validate_changes({"status": "Succeeded", "changes": [{
            "changeType": kind, "resourceId": PREFLIGHT.BASE + "/providers/Microsoft.Web/sites/" + resource,
            "delta": delta,
        }]})


@pytest.mark.parametrize("status", ["Failed", "Running", None])
def test_preview_must_be_successfully_completed(status):
    with pytest.raises(RuntimeError):
        PREFLIGHT.validate_changes({"status": status, "changes": []})


def test_shared_plan_preview_allows_only_approved_sku_change():
    preview = {"status": "Succeeded", "changes": [{
        "changeType": "Modify",
        "resourceId": PREFLIGHT.BASE + "/providers/Microsoft.Web/serverfarms/" + PREFLIGHT.PLAN,
        "delta": [{"path": "sku.name", "before": "F1", "after": "S1"}],
    }]}
    PREFLIGHT.validate_changes(preview)
    preview["changes"][0]["delta"].append({"path": "properties.zoneRedundant"})
    with pytest.raises(RuntimeError):
        PREFLIGHT.validate_changes(preview)
