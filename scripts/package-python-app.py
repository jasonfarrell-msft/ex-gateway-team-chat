"""Build a private App Service ZIP from the two locally built pure-Python wheels."""

import hashlib
import json
from pathlib import Path
import subprocess
import sys
import zipfile

ROOT = Path(__file__).resolve().parents[1]
PACKAGES = ROOT / "artifacts" / "python" / "packages"
OUTPUT = ROOT / "artifacts" / "python" / "azure"
WHEELS = (
    "teamchat_ai_gateway_client-0.1.0-py3-none-any.whl",
    "teamchat_gateway_web-0.1.0-py3-none-any.whl",
)


def main():
    if subprocess.check_output(["git", "status", "--porcelain"], cwd=ROOT, text=True).strip():
        raise SystemExit("Commit intended source before packaging an Azure revision.")
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    build_python = ROOT / "artifacts" / "python-venv" / "bin" / "python"
    for project in ("ai_gateway_client_python", "gateway_chat_api_python"):
        subprocess.run(
            [str(build_python), "-m", "build", "--wheel", "--outdir", str(PACKAGES),
             str(ROOT / "src" / project)], cwd=ROOT, check=True,
        )
    OUTPUT.mkdir(parents=True, exist_ok=True)
    manifest = {
        "revision": revision, "runtime": "PYTHON|3.14",
        "wheels": {name: hashlib.sha256((PACKAGES / name).read_bytes()).hexdigest() for name in WHEELS},
    }
    destination = OUTPUT / "teamchat-python.zip"
    with zipfile.ZipFile(destination, "w", zipfile.ZIP_DEFLATED) as archive:
        for name in WHEELS:
            archive.write(PACKAGES / name, "wheels/" + name)
        archive.writestr("requirements.txt", "".join("./wheels/" + name + "\n" for name in WHEELS))
        archive.writestr("deployment-manifest.json", json.dumps(manifest, indent=2) + "\n")
    (OUTPUT / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(destination.relative_to(ROOT))
    print(json.dumps(manifest, indent=2))


if __name__ == "__main__":
    main()
