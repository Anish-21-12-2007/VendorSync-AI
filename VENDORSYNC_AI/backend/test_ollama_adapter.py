"""Unit tests for Ollama local AI integration in VendorSync AI backend."""

from __future__ import annotations

import asyncio
import json
import sys
from pathlib import Path

import httpx

BACKEND_DIR = Path(__file__).resolve().parent
if str(BACKEND_DIR) not in sys.path:
    sys.path.insert(0, str(BACKEND_DIR))

import config  # noqa: E402
from llm_adapter import ChatGptLoginAdapter, _extract_json_object  # noqa: E402


def test_config_defaults_to_ollama_when_no_cloud_configured(monkeypatch, tmp_path):
    monkeypatch.setattr(config, "BACKEND_DIR", tmp_path)
    for var in ("LLM_PROVIDER", "GEMINI_API_KEY", "GROK_API_KEY", "XAI_API_KEY", "OLLAMA_BASE_URL", "OLLAMA_MODEL"):
        monkeypatch.delenv(var, raising=False)
    settings = config.get_settings()
    assert settings.llm_provider == "ollama"
    assert settings.ollama_base_url == "http://localhost:11434/v1"
    assert settings.ollama_model == "qwen3:8b"
    assert settings.chatgpt_model == "qwen3:8b"


def test_config_switches_to_cloud_and_respects_explicit_provider(monkeypatch, tmp_path):
    monkeypatch.setattr(config, "BACKEND_DIR", tmp_path)
    monkeypatch.delenv("LLM_PROVIDER", raising=False)
    monkeypatch.setenv("GEMINI_API_KEY", "synthetic-gemini")
    assert config.get_settings().llm_provider == "gemini"
    assert config.get_settings().chatgpt_model == "gemini-2.5-flash"

    monkeypatch.setenv("LLM_PROVIDER", "local")
    assert config.get_settings().llm_provider == "local"

    monkeypatch.setenv("LLM_PROVIDER", "ollama")
    assert config.get_settings().llm_provider == "ollama"
    assert config.get_settings().chatgpt_model == "qwen3:8b"

    monkeypatch.setenv("OLLAMA_BASE_URL", "http://127.0.0.1:11434")
    assert config.get_settings().ollama_base_url == "http://127.0.0.1:11434/v1"


def test_extract_json_strips_think_blocks():
    raw = '<think>Considering fields {"bad": 1}\n</think>\n```json\n{"mapped_values": {"gstin": "36ABCDE1234F1Z5"}}\n```'
    parsed = _extract_json_object(raw)
    assert parsed == {"mapped_values": {"gstin": "36ABCDE1234F1Z5"}}


def test_ollama_adapter_completes_json_and_falls_back_cleanly(monkeypatch, tmp_path):
    calls = []

    async def mock_post(self, url, headers=None, json=None):  # noqa: A002
        calls.append((url, headers, json))
        req = httpx.Request("POST", url)
        return httpx.Response(
            200,
            request=req,
            json={
                "choices": [
                    {
                        "message": {
                            "role": "assistant",
                            "content": '<think>quick check</think>{"mapped_values":{"city":"Hyderabad"}}',
                        }
                    }
                ]
            },
        )

    monkeypatch.setattr(httpx.AsyncClient, "post", mock_post)
    adapter = ChatGptLoginAdapter(tmp_path / "oauth.json", model="qwen3:8b", provider="ollama")
    assert adapter.is_session_active is True
    parsed, mode = asyncio.run(adapter.complete_json(instructions="Extract", prompt="Hyderabad"))
    assert mode == "ollama"
    assert parsed == {"mapped_values": {"city": "Hyderabad"}}
    assert calls[0][0] == "http://localhost:11434/v1/chat/completions"
    assert calls[0][1]["Authorization"] == "Bearer ollama"
    assert calls[0][2]["model"] == "qwen3:8b"
    assert calls[0][2]["reasoning_effort"] == "none"

    async def offline(self, url, headers=None, json=None):  # noqa: A002
        raise httpx.ConnectError("offline")

    monkeypatch.setattr(httpx.AsyncClient, "post", offline)
    parsed_off, mode_off = asyncio.run(adapter.complete_json(instructions="Extract", prompt="Hyderabad"))
    assert (parsed_off, mode_off) == (None, "local_rule_fallback")


def test_cloud_429_falls_back_to_ollama(monkeypatch, tmp_path):
    monkeypatch.setenv("GEMINI_API_KEY", "synthetic-gemini")

    async def mock_post(self, url, headers=None, json=None):  # noqa: A002
        req = httpx.Request("POST", url)
        if "generativelanguage.googleapis.com" in url:
            return httpx.Response(429, request=req, json={"error": {"status": "RESOURCE_EXHAUSTED"}})
        return httpx.Response(
            200,
            request=req,
            json={"choices": [{"message": {"role": "assistant", "content": '{"mapped_values":{"city":"Pune"}}'}}]},
        )

    monkeypatch.setattr(httpx.AsyncClient, "post", mock_post)
    adapter = ChatGptLoginAdapter(tmp_path / "oauth.json", model="gemini-2.5-flash", provider="gemini")
    parsed, mode = asyncio.run(adapter.complete_json(instructions="Extract", prompt="Pune"))
    assert mode == "ollama"
    assert parsed == {"mapped_values": {"city": "Pune"}}


def test_ollama_provider_ignores_legacy_chatgpt_default_model(monkeypatch, tmp_path):
    seen_models = []

    async def mock_post(self, url, headers=None, json=None):  # noqa: A002
        seen_models.append(json["model"])
        req = httpx.Request("POST", url)
        return httpx.Response(
            200,
            request=req,
            json={"choices": [{"message": {"role": "assistant", "content": '{"mapped_values":{"city":"Kochi"}}'}}]},
        )

    monkeypatch.setattr(httpx.AsyncClient, "post", mock_post)
    adapter = ChatGptLoginAdapter(tmp_path / "oauth.json", provider="ollama")
    parsed, mode = asyncio.run(adapter.complete_json(instructions="Extract", prompt="Kochi"))
    assert mode == "ollama"
    assert parsed == {"mapped_values": {"city": "Kochi"}}
    assert seen_models == ["qwen3:8b"]
