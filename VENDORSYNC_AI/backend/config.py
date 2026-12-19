"""Configuration loader for VendorSync AI backend."""

from __future__ import annotations

import os
import sys
from dataclasses import dataclass
from pathlib import Path

from urllib.parse import urlparse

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


def _normalize_ollama_base_url(raw: str | None) -> str:
    candidate = (raw or "").strip().rstrip("/")
    if not candidate:
        return "http://localhost:11434/v1"
    parsed = urlparse(candidate)
    if parsed.scheme not in {"http", "https"} or (parsed.hostname or "").lower() not in {"localhost", "127.0.0.1", "::1"}:
        return "http://localhost:11434/v1"
    if not parsed.path.strip("/"):
        return f"{candidate}/v1"
    return candidate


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
    ollama_base_url: str = "http://localhost:11434/v1"
    ollama_model: str = "qwen3:8b"

    @property
    def is_hindsight_cloud_configured(self) -> bool:
        return bool(self.hindsight_api_key.strip())


def _hindsight_key() -> str:
    key = os.getenv("HINDSIGHT_API_KEY", "").strip()
    url = os.getenv("HINDSIGHT_API_URL", "https://api.hindsight.ai").strip().rstrip("/")
    if os.getenv("VENDORSYNC_HINDSIGHT_ENV") == "1" and url == "https://api.hindsight.ai":
        values = dotenv_values(BACKEND_DIR / ".env", encoding="utf-8-sig", interpolate=False)
        return key or (values.get("HINDSIGHT_API_KEY") or "").strip()
    return key


def get_settings() -> Settings:
    """Return resolved settings from environment."""
    session_rel = os.getenv("CHATGPT_SESSION_FILE", ".chatgpt_session.json").strip() or ".chatgpt_session.json"
    session_path = Path(session_rel)
    if not session_path.is_absolute():
        session_path = BACKEND_DIR / session_path

    ollama_base_url = _normalize_ollama_base_url(os.getenv("OLLAMA_BASE_URL"))
    ollama_model = os.getenv("OLLAMA_MODEL", "qwen3:8b").strip() or "qwen3:8b"

    raw_provider = os.getenv("LLM_PROVIDER", "").strip()
    provider = raw_provider or "ollama"
    if raw_provider in {"", "chatgpt_login"}:
        if os.getenv("GEMINI_API_KEY"):
            provider = "gemini"
        elif os.getenv("GROK_API_KEY") or os.getenv("XAI_API_KEY"):
            provider = "grok"
    return Settings(
        hindsight_api_key=_hindsight_key(),
        hindsight_api_url=os.getenv("HINDSIGHT_API_URL", "https://api.hindsight.ai").strip().rstrip("/"),
        hindsight_bank_id=os.getenv("HINDSIGHT_BANK_ID", "vendorsync-org-bank").strip() or "vendorsync-org-bank",
        llm_provider=provider,
        chatgpt_model={"gemini": "gemini-2.5-flash", "grok": "grok-3-mini", "ollama": ollama_model}.get(provider) or os.getenv("CHATGPT_MODEL", "").strip() or "gpt-5.4-mini",
        chatgpt_session_file=session_path,
        backend_port=PORT,
        cold_start_mode=_as_bool(os.getenv("COLD_START_MODE"), default=True),
        company_dossier_path=PROJECT_DIR / "data/company_dossier.json",
        submissions_history_path=DATA_DIR / "submissions_history.csv",
        local_memory_mirror_path=(DATA_DIR if os.getenv("VENDORSYNC_DATA") else BACKEND_DIR) / (".demo_memory_mirror.json" if os.getenv("VENDORSYNC_DEMO_FIXTURES") == "1" else ".local_memory_mirror.json"),
        ollama_base_url=ollama_base_url,
        ollama_model=ollama_model,
    )
