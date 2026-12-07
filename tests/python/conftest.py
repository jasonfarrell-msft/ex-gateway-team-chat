"""Use working-tree Python sources for deterministic development tests."""

from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[2]
sys.path[:0] = [
    str(ROOT / "src" / "ai_gateway_client_python"),
    str(ROOT / "src" / "gateway_chat_api_python"),
]
