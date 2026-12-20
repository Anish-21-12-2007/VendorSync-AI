"""ChatGPT Login OAuth + Responses API LLM adapter (mirrors VendorSyncAI ChatGptOAuth/ChatGptPlanClient)
with strict JSON parsing, retries, and clean local rule-based fallback.
"""

from __future__ import annotations

import os
import re
import argparse
import base64
import hashlib
import http.server
import json
import logging
import secrets
import socketserver
import threading
import time
import urllib.parse
import uuid
import webbrowser
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

import httpx

logger = logging.getLogger("vendorsync.llm")

OPENAI_AUTH_ISSUER = "https://auth.openai.com"
OPENAI_AUTHORIZE_URL = f"{OPENAI_AUTH_ISSUER}/api/accounts/authorize"
OPENAI_TOKEN_URL = f"{OPENAI_AUTH_ISSUER}/api/accounts/oauth/token"
OPENAI_RESOURCE = "https://api.openai.com/v1"
OPENAI_RESPONSES_URL = f"{OPENAI_RESOURCE}/responses"
CHATGPT_PLAN_SCOPE = "chatgpt.tokens.use.direct"
CHATGPT_SCOPE = f"openid profile email offline_access resource.invoke {CHATGPT_PLAN_SCOPE}"
DYNAMIC_CLIENT_ENTRYPOINT = "dynamic_agent_client"


def _b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")


def _strip_thinking(raw_text: str) -> str:
    text = re.sub(r"(?is)<think>.*?</think>", "", raw_text or "")
    text = re.sub(r"(?is)<think>.*$", "", text)
    return text.strip()


def _normalize_ollama_url(raw: str | None) -> str:
    candidate = (raw or "").strip().rstrip("/")
    if not candidate:
        return "http://localhost:11434/v1"
    parsed = urllib.parse.urlparse(candidate)
    if parsed.scheme not in {"http", "https"} or (parsed.hostname or "").lower() not in {"localhost", "127.0.0.1", "::1"}:
        return "http://localhost:11434/v1"
    if not parsed.path.strip("/"):
        return f"{candidate}/v1"
    return candidate


def _extract_json_object(raw_text: str) -> dict[str, Any]:
    """Strictly parse a JSON object from raw model text, stripping thinking blocks and markdown fences if present."""
    text = _strip_thinking(raw_text)
    if not text:
        raise ValueError("Empty LLM response")
    if text.startswith("```"):
        text = re.sub(r"^```(?:json)?\s*", "", text, flags=re.IGNORECASE)
        text = re.sub(r"\s*```$", "", text)
    try:
        parsed = json.loads(text)
    except json.JSONDecodeError:
        match = re.search(r"\{[\s\S]*\}", text)
        if not match:
            raise ValueError(f"Response did not contain a JSON object: {text[:160]}")
        parsed = json.loads(match.group(0))
    if not isinstance(parsed, dict):
        raise ValueError("Expected top-level JSON object")
    return parsed


@dataclass
class ChatGptSession:
    """Stored OAuth session credentials matching VendorSyncAI's ChatGptAccount/ChatGptTokens."""

    host_id: str
    client_id: str
    access_token: str | None
    refresh_token: str | None
    id_token: str | None
    expires_at_epoch: float
    scopes: list[str]
    email: str | None = None

    @property
    def allows_plan(self) -> bool:
        return CHATGPT_PLAN_SCOPE in self.scopes and "resource.invoke" in self.scopes

    @property
    def is_expired(self) -> bool:
        return time.time() >= (self.expires_at_epoch - 45)

    @property
    def is_usable(self) -> bool:
        return bool(self.access_token) and self.allows_plan and (not self.is_expired or bool(self.refresh_token))

    def to_dict(self) -> dict[str, Any]:
        return {
            "host_id": self.host_id,
            "client_id": self.client_id,
            "access_token": self.access_token,
            "refresh_token": self.refresh_token,
            "id_token": self.id_token,
            "expires_at_epoch": self.expires_at_epoch,
            "scopes": self.scopes,
            "email": self.email,
        }

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> ChatGptSession:
        return cls(
            host_id=str(data.get("host_id") or uuid.uuid4()),
            client_id=str(data.get("client_id") or ""),
            access_token=data.get("access_token"),
            refresh_token=data.get("refresh_token"),
            id_token=data.get("id_token"),
            expires_at_epoch=float(data.get("expires_at_epoch") or 0.0),
            scopes=list(data.get("scopes") or []),
            email=data.get("email"),
        )


class ChatGptLoginAdapter:
    """Calls ChatGPT via authenticated OAuth session or falls back cleanly to deterministic rules."""

    def __init__(
        self,
        session_file: Path,
        model: str = "gpt-5.4-mini",
        provider: str = "chatgpt_login",
        ollama_base_url: str | None = None,
        ollama_model: str | None = None,
    ) -> None:
        self.session_file = session_file
        self.model = model
        self.provider = provider
        self.ollama_base_url = _normalize_ollama_url(ollama_base_url or os.getenv("OLLAMA_BASE_URL"))
        self.ollama_model = (ollama_model or os.getenv("OLLAMA_MODEL") or "qwen3:8b").strip() or "qwen3:8b"
        self._lock = threading.Lock()
        self._session: ChatGptSession | None = self._load_session()

    def _load_session(self) -> ChatGptSession | None:
        # OAuth stays in memory. Persistent keys are owned by Windows DPAPI.
        return None

    def _save_session(self, session: ChatGptSession) -> None:
        self._session = session

    def _provider_key(self):
        if self.provider == "grok":
            return os.getenv("GROK_API_KEY") or os.getenv("XAI_API_KEY", "")
        name = {"openai": "OPENAI_API_KEY", "anthropic": "ANTHROPIC_API_KEY", "gemini": "GEMINI_API_KEY"}.get(self.provider)
        return os.getenv(name, "") if name else ""

    async def _ollama(self, instructions: str, prompt: str, model: str | None = None) -> tuple[dict[str, Any] | None, str]:
        target_model = (model or self.ollama_model or "qwen3:8b").strip()
        if not re.fullmatch(r"[A-Za-z0-9._:-]+", target_model):
            return None, "local_rule_fallback"
        url = f"{self.ollama_base_url.rstrip('/')}/chat/completions"
        headers = {"Authorization": "Bearer ollama"}
        body = {
            "model": target_model,
            "messages": [
                {"role": "system", "content": instructions},
                {"role": "user", "content": prompt},
            ],
            "reasoning_effort": "none",
        }
        try:
            async with httpx.AsyncClient(timeout=15, trust_env=False) as client:
                data = (await client.post(url, headers=headers, json=body)).raise_for_status().json()
            text = data["choices"][0]["message"]["content"]
            return _extract_json_object(text), "ollama"
        except (httpx.HTTPError, KeyError, IndexError, TypeError, ValueError):
            return None, "local_rule_fallback"

    async def _byok(self, instructions, prompt):
        key = self._provider_key()
        model = self.model
        if not key or not re.fullmatch(r"[A-Za-z0-9._:-]+", model):
            return None, "local_rule_fallback"
        messages = [{"role": "user", "content": prompt}]
        if self.provider == "anthropic":
            url = "https://api.anthropic.com/v1/messages"
            headers = {"x-api-key": key, "anthropic-version": "2023-06-01"}
            body = dict(model=model, max_tokens=1024, system=instructions, messages=messages)
        elif self.provider == "gemini":
            url = f"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent"
            headers = {"x-goog-api-key": key}
            body = {"contents": [{"parts": [{"text": instructions + "\n" + prompt}]}]}
        else:
            url = "https://api.x.ai/v1/chat/completions" if self.provider == "grok" else "https://api.openai.com/v1/chat/completions"
            headers = {"Authorization": "Bearer " + key}
            body = dict(model=model, messages=[{"role": "system", "content": instructions}, *messages])
        try:
            async with httpx.AsyncClient(timeout=8, trust_env=False) as client:
                data = (await client.post(url, headers=headers, json=body)).raise_for_status().json()
            if self.provider == "anthropic":
                text = data["content"][0]["text"]
            elif self.provider == "gemini":
                text = data["candidates"][0]["content"]["parts"][0]["text"]
            else:
                text = data["choices"][0]["message"]["content"]
            return _extract_json_object(text), self.provider
        except httpx.HTTPStatusError as exc:
            if exc.response.status_code == 429:
                return await self._ollama(instructions, prompt)
            return None, "local_rule_fallback"
        except (httpx.HTTPError, KeyError, IndexError, TypeError, ValueError):
            return None, "local_rule_fallback"

    @property
    def is_session_active(self) -> bool:
        return (
            self.provider == "ollama"
            or bool(self._provider_key())
            or self.provider == "chatgpt_login" and self._session is not None and self._session.is_usable
        )

    def status_summary(self) -> dict[str, Any]:
        return {
            "provider": self.provider,
            "model": self.model,
            "session_file": str(self.session_file),
            "session_active": self.is_session_active,
            "email": self._session.email if self._session else None,
            "expires_at": (
                datetime.fromtimestamp(self._session.expires_at_epoch, tz=timezone.utc).isoformat()
                if self._session and self._session.expires_at_epoch
                else None
            ),
        }

    def interactive_login(self, timeout_seconds: int = 180, open_browser: bool = True) -> ChatGptSession:
        """Run VendorSyncAI-compatible PKCE OAuth login via loopback http://127.0.0.1:<port>/auth/callback."""
        host_id = self._session.host_id if self._session else str(uuid.uuid4())
        prior_client_id = self._session.client_id if self._session and self._session.client_id.startswith("oaiapp_") else None
        state = _b64url(secrets.token_bytes(32))
        nonce = _b64url(secrets.token_bytes(32))
        verifier = _b64url(secrets.token_bytes(32))
        challenge = _b64url(hashlib.sha256(verifier.encode("ascii")).digest())

        callback_result: dict[str, str] = {}
        done_event = threading.Event()

        class _CallbackHandler(http.server.BaseHTTPRequestHandler):
            def log_message(self, _format: str, *_args: Any) -> None:
                return

            def do_GET(self) -> None:  # noqa: N802
                parsed = urllib.parse.urlparse(self.path)
                if parsed.path != "/auth/callback":
                    self.send_response(404)
                    self.end_headers()
                    return
                params = dict(urllib.parse.parse_qsl(parsed.query, keep_blank_values=True))
                if params.get("state") != state:
                    self.send_response(400)
                    self.end_headers()
                    self.wfile.write(b"Invalid OAuth state. Return to VendorSync AI.")
                    return
                callback_result.update(params)
                done_event.set()
                self.send_response(200)
                self.send_header("Content-Type", "text/plain; charset=utf-8")
                self.end_headers()
                self.wfile.write(b"Authorization received. Return to VendorSync AI.")

        with socketserver.TCPServer(("127.0.0.1", 0), _CallbackHandler) as server:
            port = server.server_address[1]
            redirect_uri = f"http://127.0.0.1:{port}/auth/callback"
            params = {
                "client_id": prior_client_id or DYNAMIC_CLIENT_ENTRYPOINT,
                "ext_agent_host_id": f"urn:uuid:{host_id}",
                "response_type": "code",
                "redirect_uri": redirect_uri,
                "resource": OPENAI_RESOURCE,
                "scope": CHATGPT_SCOPE,
                "state": state,
                "nonce": nonce,
                "code_challenge": challenge,
                "code_challenge_method": "S256",
            }
            if not prior_client_id:
                params["agent_name_hint"] = "VendorSyncAI"
            auth_url = f"{OPENAI_AUTHORIZE_URL}?{urllib.parse.urlencode(params)}"
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                if open_browser:
                    webbrowser.open(auth_url)
                logger.info("[LLM] Waiting for browser sign-in")
                if not done_event.wait(timeout=timeout_seconds):
                    raise TimeoutError("Timed out waiting for ChatGPT OAuth callback")
            finally:
                server.shutdown()

        if "error" in callback_result:
            raise RuntimeError(f"ChatGPT OAuth error: {callback_result['error']}")
        code = callback_result.get("code")
        issued_client = callback_result.get("client_id") or prior_client_id
        if not code or not issued_client:
            raise RuntimeError("Incomplete ChatGPT OAuth callback")

        with httpx.Client(timeout=20.0) as client:
            token_resp = client.post(
                OPENAI_TOKEN_URL,
                data={
                    "grant_type": "authorization_code",
                    "code": code,
                    "client_id": issued_client,
                    "code_verifier": verifier,
                    "redirect_uri": redirect_uri,
                    "resource": OPENAI_RESOURCE,
                },
            )
            token_resp.raise_for_status()
            body = token_resp.json()

        scopes = str(body.get("scope") or "").split()
        ttl = int(body.get("expires_in") or 3600)
        session = ChatGptSession(
            host_id=host_id,
            client_id=issued_client,
            access_token=body.get("access_token"),
            refresh_token=body.get("refresh_token"),
            id_token=body.get("id_token"),
            expires_at_epoch=time.time() + ttl,
            scopes=scopes,
        )
        self._save_session(session)
        return session

    async def _ensure_access_token(self) -> str | None:
        if not self.is_session_active or self._session is None:
            return None
        with self._lock:
            session = self._session
            if session is None:
                return None
            if not session.is_expired and session.access_token:
                return session.access_token
            if not session.refresh_token:
                return None

        async with httpx.AsyncClient(timeout=20.0) as client:
            resp = await client.post(
                OPENAI_TOKEN_URL,
                data={
                    "grant_type": "refresh_token",
                    "client_id": session.client_id,
                    "refresh_token": session.refresh_token,
                    "resource": OPENAI_RESOURCE,
                },
            )
            resp.raise_for_status()
            body = resp.json()

        ttl = int(body.get("expires_in") or 3600)
        updated = ChatGptSession(
            host_id=session.host_id,
            client_id=session.client_id,
            access_token=body.get("access_token"),
            refresh_token=body.get("refresh_token") or session.refresh_token,
            id_token=body.get("id_token") or session.id_token,
            expires_at_epoch=time.time() + ttl,
            scopes=str(body.get("scope") or "").split() or session.scopes,
            email=session.email,
        )
        with self._lock:
            self._save_session(updated)
        return updated.access_token

    async def complete_json(
        self,
        *,
        instructions: str,
        prompt: str,
        retries: int = 2,
    ) -> tuple[dict[str, Any] | None, str]:
        """Call ChatGPT Responses API (SSE) with strict JSON parsing and retry handling.

        Returns `(parsed_dict, mode_label)`. When no active ChatGPT login session exists
        or remote inference fails after retries, returns `(None, "local_rule_fallback")`.
        """
        if self.provider == "ollama":
            target_model = self.ollama_model if not self.model or self.model == "gpt-5.4-mini" else self.model
            return await self._ollama(instructions, prompt, model=target_model)
        if self.provider != "chatgpt_login":
            return await self._byok(instructions, prompt)
        try:
            token = await self._ensure_access_token()
        except Exception as exc:
            logger.warning("[LLM] ChatGPT session refresh failed (%s); using local fallback.", exc)
            return None, "local_rule_fallback"

        if not token:
            return None, "local_rule_fallback"

        payload = {
            "model": self.model,
            "store": False,
            "stream": True,
            "instructions": instructions,
            "input": [{"role": "user", "content": prompt}],
            "include": ["reasoning.encrypted_content"],
        }
        headers = {
            "Authorization": f"Bearer {token}",
            "Content-Type": "application/json",
            "Accept": "text/event-stream",
        }

        last_err: Exception | None = None
        for attempt in range(retries + 1):
            try:
                text = await self._stream_responses_text(headers, payload)
                parsed = _extract_json_object(text)
                return parsed, "chatgpt_login"
            except httpx.HTTPStatusError as exc:
                if exc.response.status_code == 429:
                    logger.warning("[LLM] ChatGPT returned HTTP 429; falling back to local Ollama.")
                    return await self._ollama(instructions, prompt)
                last_err = exc
                logger.warning("[LLM] ChatGPT Responses attempt %d failed: %s", attempt + 1, exc)
                if attempt < retries:
                    payload["instructions"] = (
                        instructions + "\nCRITICAL: Output ONLY a single valid JSON object with no markdown."
                    )
            except Exception as exc:
                last_err = exc
                logger.warning("[LLM] ChatGPT Responses attempt %d failed: %s", attempt + 1, exc)
                if attempt < retries:
                    payload["instructions"] = (
                        instructions + "\nCRITICAL: Output ONLY a single valid JSON object with no markdown."
                    )
        logger.warning("[LLM] Exhausted ChatGPT retries (%s); falling back to local rules.", last_err)
        return None, "local_rule_fallback"

    async def _stream_responses_text(self, headers: dict[str, str], payload: dict[str, Any]) -> str:
        """Read SSE events from OpenAI Responses API exactly like VendorSyncAI ChatGptPlanClient."""
        deltas: list[str] = []
        completed_text: str | None = None

        async with httpx.AsyncClient(timeout=60.0) as client:
            async with client.stream("POST", OPENAI_RESPONSES_URL, headers=headers, json=payload) as resp:
                resp.raise_for_status()
                data_lines: list[str] = []
                async for line in resp.aiter_lines():
                    if line.startswith("data:"):
                        data_lines.append(line[5:].lstrip())
                        continue
                    if line != "":
                        continue
                    if not data_lines:
                        continue
                    raw = "\n".join(data_lines)
                    data_lines.clear()
                    if raw == "[DONE]":
                        break
                    event = json.loads(raw)
                    ev_type = event.get("type")
                    if ev_type == "response.output_text.delta":
                        delta = event.get("delta") or ""
                        if delta:
                            deltas.append(delta)
                    elif ev_type == "response.completed":
                        resp_obj = event.get("response") or {}
                        if resp_obj.get("status") != "completed":
                            raise RuntimeError(f"Responses status={resp_obj.get('status')}")
                        completed_text = self._extract_completed_text(resp_obj)
                        break
                    elif ev_type in {"response.failed", "response.incomplete", "response.cancelled", "error"}:
                        raise RuntimeError(f"Responses stream ended with {ev_type}")

        return completed_text if completed_text else "".join(deltas)

    @staticmethod
    def _extract_completed_text(resp_obj: dict[str, Any]) -> str:
        parts: list[str] = []
        for item in resp_obj.get("output") or []:
            if item.get("type") == "message":
                for block in item.get("content") or []:
                    if block.get("type") == "output_text":
                        parts.append(block.get("text") or "")
        return "".join(parts)


def _cli() -> int:
    from config import get_settings

    parser = argparse.ArgumentParser(description="VendorSync ChatGPT Login Session Utility")
    parser.add_argument("--login", action="store_true", help="Launch ChatGPT OAuth PKCE browser sign-in")
    parser.add_argument("--status", action="store_true", help="Show ChatGPT login session status")
    args = parser.parse_args()

    settings = get_settings()
    adapter = ChatGptLoginAdapter(
        session_file=settings.chatgpt_session_file,
        model=settings.chatgpt_model,
        provider=settings.llm_provider,
    )
    if args.login:
        session = adapter.interactive_login()
        print(f"Signed in to ChatGPT (client_id={session.client_id}, scopes={len(session.scopes)})")
        return 0
    print(json.dumps(adapter.status_summary(), indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(_cli())
