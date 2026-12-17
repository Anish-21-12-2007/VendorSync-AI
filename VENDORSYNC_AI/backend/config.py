"""Configuration loader for VendorSync AI backend."""

from __future__ import annotations

import os
import sys
from dataclasses import dataclass
from pathlib import Path

from dotenv import dotenv_values, load_dotenv

BACKEND_DIR = Path(__file__).resolve().parent
PROJECT_DIR = BACKEND_DIR.parent
sys.path.insert(0, str(PROJECT_DIR))
from services import DATA as DATA_DIR, PORT

if not os.getenv("VENDORSYNC_MANAGED"):
    load_dotenv(BACKEND_DIR / ".env")


def _as_bool(value: str | None, default: bool = False) -> bool:
    if value is None:
        return default
    return value.strip().lower() in {"1", "true", "yes", "on"}


@dataclass(frozen=True)
class Settings:
    """Runtime settings loaded from backend/.env and environment variables."""

    hindsight_api_key: str
    hindsight_api_url: str
    hindsight_bank_id: str
    llm_provider: str
    chatgpt_model: str
    chatgpt_session_file: Path
    backend_port: int
    cold_start_mode: bool
    company_dossier_path: Path
    submissions_history_path: Path
    local_memory_mirror_path: Path

    @property
    def is_hindsight_cloud_configured(self) -> bool:
        return bool(self.hindsight_api_key.strip())


def _hindsight_key() -> str:
    key = os.getenv("HINDSIGHT_API_KEY", "").strip()
    url = os.getenv("HINDSIGHT_API_URL", "https://api.hindsight.ai").strip().rstrip("/")
    if os.getenv("VENDORSYNC_HINDSIGHT_ENV") == "1" and url == "https://api.hindsight.ai":
        values = dotenv_values(BACKEND_DIR / ".env", encoding="utf-8-sig", interpolate=False)
        return (values.get("HINDSIGHT_API_KEY") or "").strip() or key
    return key


def get_settings() -> Settings:
    """Return resolved settings from environment."""
    session_rel = os.getenv("CHATGPT_SESSION_FILE", ".chatgpt_session.json").strip() or ".chatgpt_session.json"
    session_path = Path(session_rel)
    if not session_path.is_absolute():
        session_path = BACKEND_DIR / session_path

    return Settings(
        hindsight_api_key=_hindsight_key(),
        hindsight_api_url=os.getenv("HINDSIGHT_API_URL", "https://api.hindsight.ai").strip().rstrip("/"),
        hindsight_bank_id=os.getenv("HINDSIGHT_BANK_ID", "vendorsync-org-bank").strip() or "vendorsync-org-bank",
        llm_provider=os.getenv("LLM_PROVIDER", "chatgpt_login").strip() or "chatgpt_login",
        chatgpt_model=os.getenv("CHATGPT_MODEL", "gpt-5.4-mini").strip() or "gpt-5.4-mini",
        chatgpt_session_file=session_path,
        backend_port=PORT,
        cold_start_mode=_as_bool(os.getenv("COLD_START_MODE"), default=True),
        company_dossier_path=PROJECT_DIR / "data/company_dossier.json",
        submissions_history_path=DATA_DIR / "submissions_history.csv",
        local_memory_mirror_path=(DATA_DIR if os.getenv("VENDORSYNC_DATA") else BACKEND_DIR) / ".local_memory_mirror.json",
    )
