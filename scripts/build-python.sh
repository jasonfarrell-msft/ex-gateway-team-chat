#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
python3 -c 'import sys; assert sys.version_info >= (3, 12), "Python 3.12+ required"'
python3 -m venv artifacts/python-venv
PYTHON=artifacts/python-venv/bin/python
"$PYTHON" -m pip install -r tests/python/requirements.txt
mkdir -p artifacts/python/packages
"$PYTHON" -m build --wheel --outdir artifacts/python/packages src/ai_gateway_client_python
"$PYTHON" -m build --wheel --outdir artifacts/python/packages src/gateway_chat_api_python
"$PYTHON" -m pip download --only-binary=:all: \
    --find-links artifacts/python/packages --dest artifacts/python/packages \
    artifacts/python/packages/teamchat_ai_gateway_client-0.1.0-py3-none-any.whl \
    artifacts/python/packages/teamchat_gateway_web-0.1.0-py3-none-any.whl
"$PYTHON" -m pip install --no-index --find-links artifacts/python/packages \
    --force-reinstall teamchat-ai-gateway-client==0.1.0 teamchat-gateway-web==0.1.0
printf '\nLocal wheels and dependencies: artifacts/python/packages\n'
