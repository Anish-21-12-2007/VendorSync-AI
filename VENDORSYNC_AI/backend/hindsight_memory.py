"""3-layer Hindsight Cloud memory manager with local JSON mirror fallback for offline mode.

Layers:
1. company_data  - Corporate onboarding details (cold-start or full dossier)
2. workflow_pref - Chrome profile Ops-Admin, date format DD/MM/YYYY, receipt folder
3. portal_rule   - Portal rejection diagnostics & formatting rules
"""

from __future__ import annotations

import os
import asyncio
import time
import json
import logging
import re
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from hindsight_client import Hindsight

from config import Settings
from models import MemoryEvent, MemoryReference

logger = logging.getLogger("vendorsync.hindsight")

LAYER_COMPANY_DATA = "company_data"
LAYER_WORKFLOW_PREF = "workflow_pref"
LAYER_PORTAL_RULE = "portal_rule"


def _now_iso() -> str:
    return datetime.now(timezone.utc).isoformat()


def _tokenize(text: str) -> set[str]:
    return set(re.findall(r"[a-z0-9_]+", text.lower()))


class HindsightMemoryManager:
    """Manages Hindsight Cloud recall/reflect/retain across 3 semantic memory layers."""

    def __init__(self, settings: Settings) -> None:
        self.settings = settings
        self.bank_id = settings.hindsight_bank_id
        self.cold_start_mode = settings.cold_start_mode
        self._client: Hindsight | None = None
        self._cloud_active: bool = False
        self._events: list[MemoryEvent] = []
        self._bank_initialized: bool = False
        self._retry_at = 0.0
        self._connect_lock = asyncio.Lock()

        # Structured local mirror (source of truth ONLY when HINDSIGHT_API_KEY is blank/unreachable,
        # and fast structured cache alongside Hindsight Cloud).
        self._store: dict[str, Any] = {
            "company_data": {},
            "workflow_pref": {},
            "portal_rules": [],  # list of {"id", "field", "rule", "portal_name", "timestamp"}
            "raw_items": [],
        }

        if settings.is_hindsight_cloud_configured:
            self._client = Hindsight(
                base_url=settings.hindsight_api_url,
                api_key=settings.hindsight_api_key,
                timeout=20.0,
                user_agent="vendorsync-ai/1.0.0",
            )
            logger.info(
                "[Hindsight] Connecting to cloud -> url=%s bank_id=%s",
                settings.hindsight_api_url,
                self.bank_id,
            )
        else:
            self._cloud_active = False
            logger.warning(
                "[Hindsight] OFFLINE LOCAL MIRROR ACTIVE -> HINDSIGHT_API_KEY is blank in backend/.env. "
                "Set HINDSIGHT_API_KEY to enable live Hindsight Cloud (%s).",
                settings.hindsight_api_url,
            )

        self.demo_fixtures = os.environ.get("VENDORSYNC_DEMO_FIXTURES") == "1"
        self._load_or_seed_mirror(cold_start=self.cold_start_mode)

    @property
    def hindsight_mode(self) -> str:
        return "live_cloud" if self._cloud_active else "local_mirror"

    def _load_dossier(self) -> dict[str, Any]:
        if not self.settings.company_dossier_path.exists():
            return {}
        return json.loads(self.settings.company_dossier_path.read_text(encoding="utf-8"))

    def _save_mirror(self) -> None:
        self.settings.local_memory_mirror_path.parent.mkdir(parents=True, exist_ok=True)
        temp = self.settings.local_memory_mirror_path.with_suffix(".tmp")
        temp.write_text(
            json.dumps(self._store, indent=2),
            encoding="utf-8",
        )

        temp.replace(self.settings.local_memory_mirror_path)

    @property
    def inbox(self):
        return self._store.setdefault("inbox", {})

    @property
    def auto_promote(self):
        return self._store.get("auto_promote", False)

    def update_inbox(self, name=None, item=None, auto=None):
        if name:
            self.inbox[name] = item
        if auto is not None:
            self._store["auto_promote"] = auto
        self._save_mirror()

    @property
    def hints(self):
        return {} if not self.demo_fixtures or self._store.get("custom") else self._load_dossier().get("human_answers_for_demo", {})

    async def promote(self, name, facts, replace):
        if replace:
            self._events.clear()
            for prior in self.inbox.values():
                if prior.get("status") == "Active":
                    prior["status"] = "Previous supplier"
            self._store.update(company_data={}, raw_items=[], portal_rules=[],
                               custom=True, demo_tag=f"supplier:{uuid.uuid4().hex}")
        for key, value in facts.items():
            await self.retain_company_fact(canonical_key=key, value=value,
                                           portal_name="dossier", field_label=key, question=name)

    def _load_or_seed_mirror(self, *, cold_start: bool) -> int:
        if self.settings.local_memory_mirror_path.exists():
            try:
                loaded = json.loads(self.settings.local_memory_mirror_path.read_text(encoding="utf-8"))
                if isinstance(loaded, dict) and "company_data" in loaded and "workflow_pref" in loaded:
                    self._store = loaded
                    return (
                        len(self._store["company_data"])
                        + len(self._store["workflow_pref"])
                        + len(self._store.get("portal_rules", []))
                    )
            except Exception as exc:
                logger.warning("[Hindsight] Unreadable mirror (%s)", type(exc).__name__)
        return self._seed_mirror_from_dossier(cold_start=cold_start) if self.demo_fixtures else 0

    def _seed_mirror_from_dossier(self, *, cold_start: bool) -> int:
        dossier = self._load_dossier()
        company_data: dict[str, Any] = {}
        if cold_start:
            subset = dossier.get("cold_start_subset") or {}
            company_data = dict(subset)
        else:
            profile = dossier.get("company_profile") or {}
            flat_map = {
                "legal_name": profile.get("legal_name"),
                "trade_name": profile.get("trade_name"),
                "entity_type": profile.get("entity_type"),
                "account_type": profile.get("account_type"),
                "cin": profile.get("cin"),
                "gstin": profile.get("gstin"),
                "pan": profile.get("pan"),
                "msme_udyam_id": profile.get("msme_udyam_id"),
                "incorporation_date": profile.get("incorporation_date"),
                "corporate_email": profile.get("corporate_email"),
                "phone": profile.get("phone"),
                "website": profile.get("website"),
                "registered_address": profile.get("registered_address"),
            }
            addr = profile.get("address") or {}
            flat_map.update({
                "city": addr.get("city"),
                "state": addr.get("state"),
                "pin_code": addr.get("pin_code"),
                "country": addr.get("country"),
            })
            sig = profile.get("authorized_signatory") or {}
            flat_map.update({
                "authorized_signatory_name": sig.get("name"),
                "authorized_signatory_designation": sig.get("designation"),
                "authorized_signatory_din": sig.get("din"),
            })
            bank = profile.get("bank_details") or {}
            flat_map.update({
                "bank_name": bank.get("bank_name"),
                "bank_branch": bank.get("branch"),
                "bank_account_number": bank.get("account_number"),
                "ifsc_code": bank.get("ifsc_code"),
            })
            fin = profile.get("financials") or {}
            flat_map.update({
                "fy25_turnover_inr": str(fin.get("fy25_turnover_inr")) if fin.get("fy25_turnover_inr") else None,
                "sac_code": fin.get("sac_code"),
                "payment_terms": fin.get("default_payment_terms"),
            })
            comp = profile.get("compliance") or {}
            flat_map.update({
                "iso_27001_cert_id": comp.get("iso_27001_cert_id"),
                "soc2_status": comp.get("soc2_status"),
            })
            company_data = {k: v for k, v in flat_map.items() if v is not None}

        workflow_pref = dict(
            dossier.get("workflow_preferences")
            or {
                "profile_name": "Ops-Admin",
                "date_format": "DD/MM/YYYY",
                "receipt_folder": "data/receipts",
                "currency": "INR",
                "auto_upload_pdfs": True,
            }
        )

        raw_items: list[dict[str, Any]] = []
        for k, v in company_data.items():
            raw_items.append(
                {
                    "layer": LAYER_COMPANY_DATA,
                    "key": k,
                    "value": v,
                    "content": f"Company Data Memory: {k} = {v}",
                    "tags": [f"layer:{LAYER_COMPANY_DATA}", "company:active"],
                    "timestamp": _now_iso(),
                }
            )
        for k, v in workflow_pref.items():
            raw_items.append(
                {
                    "layer": LAYER_WORKFLOW_PREF,
                    "key": k,
                    "value": v,
                    "content": f"Workflow Preference Memory: {k} = {v}",
                    "tags": [f"layer:{LAYER_WORKFLOW_PREF}", "company:active"],
                    "timestamp": _now_iso(),
                }
            )

        self._store = {
            "company_data": company_data,
            "workflow_pref": workflow_pref,
            "portal_rules": [],
            "raw_items": raw_items,
        }
        self._save_mirror()
        return len(raw_items)

    def _record_event(
        self,
        *,
        operation: str,
        layer: str,
        portal_name: str | None,
        query_or_content: str,
        result_summary: str,
        source: str | None = None,
    ) -> None:
        if not (source == "cpp_native_watcher" and re.fullmatch(r"watcher-[a-f0-9]{10}\.(?:pdf|json)", query_or_content)):
            query_or_content = "[private]"
        if operation == "REFLECT":
            result_summary = "Reflection completed"
        if operation == "RETAIN":
            outcome = "Hindsight Cloud" if self._cloud_active else "Local Mirror"
            result_summary = f"{outcome} · " + (result_summary if source == "cpp_native_watcher" else "Memory accepted")
        if portal_name and not re.fullmatch(r"portal-\d+|kyc|procurement", portal_name):
            portal_name = "[private]"
        event = MemoryEvent(
            id=f"mem-{uuid.uuid4().hex[:10]}",
            timestamp=_now_iso(),
            operation=operation,
            layer=layer,
            portal_name=portal_name,
            query_or_content=query_or_content,
            result_summary=result_summary,
            mode=self.hindsight_mode,
            source=source,
        )
        self._events.append(event)
        if len(self._events) > 500:
            self._events = self._events[-500:]

    def _scope(self) -> list[str]:
        # A demo reset starts fresh without deleting other sessions from the cloud bank.
        return [self._store["demo_tag"]] if "demo_tag" in self._store else []

    async def close(self) -> None:
        if self._client:
            await self._client.aclose()

    def _offline(self, exc: Exception) -> None:
        # Never log HTTP headers or API response bodies.
        logger.warning("[Hindsight] %s (status %s). Retrying in 20s.",
                       type(exc).__name__, getattr(exc, "status", None))
        self._cloud_active = self._bank_initialized = False
        self._retry_at = time.monotonic() + 20

    def _document_id(self, layer: str, key: str) -> str:
        scope = self._store.get("demo_tag", "default").replace(":", "-")
        return f"vendorsync-{scope}-{layer}-{key}"

    async def ensure_initialized(self) -> None:
        if self._client is None or self._bank_initialized or time.monotonic() < self._retry_at:
            return
        async with self._connect_lock:
            if self._bank_initialized or time.monotonic() < self._retry_at:
                return
            try:
                await self._client.acreate_bank(
                    bank_id=self.bank_id, name="VendorSync AI Organizational Memory",
                    mission="Maintain supplier facts, workflow preferences and portal validation rules.",
                )
                if self.demo_fixtures:
                    await self._sync_seed_to_cloud()
                self._bank_initialized = self._cloud_active = True
            except Exception as exc:
                self._offline(exc)

    async def _retain(self, **kwargs) -> None:
        # Wait for cloud acceptance. Indexing runs on the service while the next field is filled.
        response = await self._client.aretain(bank_id=self.bank_id, retain_async=True, **kwargs)
        if not response.success:
            raise RuntimeError("Cloud declined the memory")

    async def _sync_seed_to_cloud(self) -> None:
        if self._client is None:
            return
        items = []
        for layer, label in (
            (LAYER_COMPANY_DATA, "Active supplier data"),
            (LAYER_WORKFLOW_PREF, "Workflow Preference Memory for VendorSync operator"),
        ):
            for key, value in self._store[layer].items():
                items.append(dict(
                    content=f"{label}: {key} is {json.dumps(value)}.",
                    context=layer, document_id=self._document_id(layer, key), update_mode="replace",
                    tags=[f"layer:{layer}", "company:active", *self._scope()], metadata={"layer": layer, "key": key, "value": str(value)},
                ))
        for rule in self._store.get("portal_rules", []):
            items.append(dict(content=rule["rule"], context=LAYER_PORTAL_RULE,
                              document_id=self._document_id(LAYER_PORTAL_RULE, rule["id"]),
                              tags=["layer:portal_rule", "company:active", *self._scope()],
                              update_mode="replace"))
        if items:
            ack = await self._client.aretain_batch(bank_id=self.bank_id, items=items, retain_async=True)
            if not ack.success:
                raise RuntimeError("Cloud declined seed records")

    async def retain_drop(self, filename: str, content: str, detection_us: int | None) -> None:
        import hashlib

        await self.ensure_initialized()
        source = "cpp_native_watcher"
        doc_id = "drop-" + hashlib.sha256(content.encode()).hexdigest()
        tags = [f"layer:{LAYER_COMPANY_DATA}", f"source:{source}"]
        if self._cloud_active and self._client:
            try:
                await self._send_drop(filename, content, doc_id, tags, source)
            except Exception as exc:
                self._offline(exc)
        self._store.setdefault("incoming", {})[doc_id] = {
            "filename": filename, "content": content, "source": source, "timestamp": _now_iso()
        }
        self._save_mirror()
        timing = "" if detection_us is None else f" in {detection_us} µs"
        self._record_event(operation="RETAIN", layer=LAYER_COMPANY_DATA, portal_name=None,
                           source=source, query_or_content=filename,
                           result_summary=f"Detected{timing} · retained {len(content)} characters")

    async def _send_drop(self, filename, content, doc_id, tags, source):
        response = await self._client.aretain(
            bank_id=self.bank_id, content=content, context=LAYER_COMPANY_DATA,
            document_id=doc_id, update_mode="replace", tags=tags,
            metadata={"source": source, "filename": filename},
        )
        if not response.success:
            raise RuntimeError("Hindsight declined the document")

    async def retain_company_fact(
        self,
        *,
        canonical_key: str,
        value: Any,
        portal_name: str,
        field_label: str,
        question: str = "",
    ) -> None:
        """Retain a learned company onboarding answer into Company Data Memory."""
        await self.ensure_initialized()
        self._store["company_data"][canonical_key] = value
        content = (
            f"Company Data Memory (learned on {portal_name}): "
            f"Field '{field_label}' (canonical key '{canonical_key}') = {json.dumps(value)}."
        )
        if question:
            content += f" Question asked: {question}"

        self._store["raw_items"].append(
            {
                "layer": LAYER_COMPANY_DATA,
                "key": canonical_key,
                "value": value,
                "content": content,
                "tags": [f"layer:{LAYER_COMPANY_DATA}", "company:active", f"portal:{portal_name}"],
                "timestamp": _now_iso(),
            }
        )
        self._save_mirror()

        if self._cloud_active and self._client is not None:
            try:
                await self._retain(
                    content=content,
                    context=LAYER_COMPANY_DATA,
                    document_id=self._document_id(LAYER_COMPANY_DATA, canonical_key),
                    update_mode="replace",
                    tags=[f"layer:{LAYER_COMPANY_DATA}", "company:active", *self._scope()],
                    metadata={"layer": LAYER_COMPANY_DATA, "key": canonical_key, "value": str(value), "portal": portal_name},
                )
            except Exception as exc:
                self._offline(exc)

        self._record_event(
            operation="RETAIN",
            layer=LAYER_COMPANY_DATA,
            portal_name=portal_name,
            query_or_content=f"{canonical_key} = {value}",
            result_summary=f"Stored canonical company fact '{canonical_key}' from {portal_name}",
        )

    async def retain_portal_rule(
        self,
        *,
        portal_name: str,
        target_field: str | None,
        error_message: str,
        learned_rule: str,
        corrected_value: Any = None,
    ) -> None:
        """Retain a portal validation rejection rule into Portal Rejection & Rule Memory."""
        await self.ensure_initialized()
        entry = {
            "id": f"rule-{uuid.uuid4().hex[:8]}",
            "portal_name": portal_name,
            "field": target_field or "general",
            "rule": learned_rule,
            "error_message": error_message,
            "timestamp": _now_iso(),
        }
        # Avoid duplicate identical rule strings
        existing = [r for r in self._store.get("portal_rules", []) if r.get("rule") == learned_rule]
        if not existing:
            self._store.setdefault("portal_rules", []).append(entry)

        content = (
            f"Portal Rejection & Rule Memory (encountered on {portal_name}): "
            f"Validation error '{error_message}' for field '{target_field or 'unknown'}'. "
            f"Learned formatting/validation rule: {learned_rule}."
        )
        if corrected_value is not None:
            content += f" Corrected canonical value: {json.dumps(corrected_value)}."

        self._store["raw_items"].append(
            {
                "layer": LAYER_PORTAL_RULE,
                "key": target_field or "general",
                "value": learned_rule,
                "content": content,
                "tags": [f"layer:{LAYER_PORTAL_RULE}", "company:active", f"portal:{portal_name}"],
                "timestamp": _now_iso(),
            }
        )
        self._save_mirror()

        if self._cloud_active and self._client is not None:
            try:
                await self._retain(
                    content=content,
                    context=LAYER_PORTAL_RULE,
                    document_id=self._document_id(LAYER_PORTAL_RULE, entry["id"]),
                    update_mode="replace",
                    tags=[f"layer:{LAYER_PORTAL_RULE}", "company:active", *self._scope()],
                    metadata={
                        "layer": LAYER_PORTAL_RULE,
                        "field": target_field or "general",
                        "portal": portal_name,
                    },
                )
            except Exception as exc:
                self._offline(exc)

        self._record_event(
            operation="RETAIN",
            layer=LAYER_PORTAL_RULE,
            portal_name=portal_name,
            query_or_content=learned_rule,
            result_summary=f"Learned portal validation rule for '{target_field or 'general'}'",
        )

    async def desktop_facts(self, query: str) -> dict[str, str]:
        """Use structured answers only, respecting demo isolation and local overrides."""
        if not self._cloud_active or not self._client or self._scope():
            return {}
        try:
            result = await self._client.arecall(bank_id=self.bank_id, query=query,
                tags=["layer:form_fact", "layer:workflow_pref"], tags_match="any",
                max_tokens=2048, budget="mid")
            facts = {}
            for item in result.results:
                meta = getattr(item, "metadata", None) or {}
                key, value = meta.get("key"), meta.get("value")
                if key and value and meta.get("layer") in ("form_fact", "workflow_pref"):
                    facts.setdefault(key, value)
            return facts
        except Exception as exc:
            self._offline(exc)
            return {}

    async def recall_layer(
        self,
        *,
        layer: str,
        query: str,
        portal_name: str,
    ) -> list[MemoryReference]:
        """Recall relevant memories from a specific Hindsight memory layer."""
        await self.ensure_initialized()
        recalled: list[MemoryReference] = []

        if self._cloud_active and self._client is not None:
            try:
                resp = await self._client.arecall(
                    bank_id=self.bank_id,
                    query=query,
                    tags=[f"layer:{layer}", *self._scope()],
                    tags_match="all_strict",
                    max_tokens=2048,
                    budget="mid",
                )
                for item in getattr(resp, "results", []) or []:
                    recalled.append(
                        MemoryReference(
                            layer=layer,
                            content=item.text,
                            source="hindsight_cloud",
                            score=None,
                            tags=list(item.tags or []),
                        )
                    )
            except Exception as exc:
                self._offline(exc)

        source = "hindsight_cloud" if recalled else "local_mirror"
        # Newly accepted rules can still be indexing during an immediate warm run.
        if not recalled or layer == LAYER_PORTAL_RULE:
            known = {r.content for r in recalled}
            recalled.extend(r for r in self._recall_from_mirror(layer=layer, query=query)
                            if r.content not in known)

        self._record_event(
            operation="RECALL", source=source,
            layer=layer,
            portal_name=portal_name,
            query_or_content=query,
            result_summary=f"Recalled {len(recalled)} memory item(s) from {layer}",
        )
        return recalled

    def _recall_from_mirror(self, *, layer: str, query: str) -> list[MemoryReference]:
        q_tokens = _tokenize(query)
        refs: list[MemoryReference] = []

        if layer == LAYER_COMPANY_DATA:
            for k, v in self._store.get("company_data", {}).items():
                text = f"{k}: {v}"
                overlap = len(q_tokens & _tokenize(text))
                score = round(0.5 + 0.5 * (overlap / max(len(q_tokens), 1)), 3)
                refs.append(
                    MemoryReference(
                        layer=layer,
                        content=f"Company Data: {k} = {v}",
                        source="local_mirror",
                        score=score,
                        tags=[f"layer:{layer}", "company:active"],
                    )
                )
            refs.sort(key=lambda r: r.score or 0.0, reverse=True)
            return refs[:30]

        if layer == LAYER_WORKFLOW_PREF:
            for k, v in self._store.get("workflow_pref", {}).items():
                refs.append(
                    MemoryReference(
                        layer=layer,
                        content=f"Workflow Preference: {k} = {v}",
                        source="local_mirror",
                        score=1.0,
                        tags=[f"layer:{layer}", "company:active"],
                    )
                )
            return refs

        if layer == LAYER_PORTAL_RULE:
            for entry in self._store.get("portal_rules", []):
                rule_text = entry.get("rule", "")
                overlap = len(q_tokens & _tokenize(f"{entry.get('field', '')} {rule_text}"))
                score = round(0.6 + 0.4 * (overlap / max(len(q_tokens), 1)), 3)
                refs.append(
                    MemoryReference(
                        layer=layer,
                        content=rule_text,
                        source="local_mirror",
                        score=score,
                        tags=[f"layer:{layer}", f"portal:{entry.get('portal_name', 'portal')}"],
                    )
                )
            refs.sort(key=lambda r: r.score or 0.0, reverse=True)
            return refs

        return refs

    async def reflect_for_portal(
        self,
        *,
        portal_name: str,
        field_labels: list[str],
    ) -> str:
        """Synthesize company readiness, browser prefs, and active portal rules via Hindsight reflect."""
        await self.ensure_initialized()
        query = (
            f"Prepare supplier onboarding context for portal '{portal_name}' with fields: "
            f"{', '.join(field_labels[:20])}. Summarize known company facts, preferred Chrome profile, "
            f"date format, and any formatting rules learned from past rejections."
        )
        summary = ""

        if self._cloud_active and self._client is not None:
            try:
                resp = await self._client.areflect(
                    bank_id=self.bank_id,
                    query=query,
                    budget="low",
                    tags=self._scope() or ["company:active"],
                )
                summary = (getattr(resp, "text", "") or "").strip()
            except Exception as exc:
                self._offline(exc)

        source = "hindsight_cloud" if summary else "local_mirror"
        if not summary:
            company_keys = sorted(self._store.get("company_data", {}).keys())
            prefs = self._store.get("workflow_pref", {})
            rules = [r.get("rule", "") for r in self._store.get("portal_rules", [])]
            summary = (
                f"Known company keys ({len(company_keys)}): {', '.join(company_keys) or 'none'}. "
                f"Browser profile: {prefs.get('profile_name', 'Ops-Admin')}, "
                f"Date format: {prefs.get('date_format', 'DD/MM/YYYY')}, "
                f"Receipt folder: {prefs.get('receipt_folder', 'data/receipts')}. "
                f"Active portal validation rules ({len(rules)}): "
                + ("; ".join(rules) if rules else "none yet.")
            )

        self._record_event(
            operation="REFLECT", source=source,
            layer="synthesis",
            portal_name=portal_name,
            query_or_content=f"Synthesize onboarding context for {portal_name} ({len(field_labels)} fields)",
            result_summary=summary[:240],
        )
        return summary

    def get_company_facts(self) -> dict[str, Any]:
        return dict(self._store.get("company_data", {}))

    def get_workflow_prefs(self) -> dict[str, Any]:
        return dict(self._store.get("workflow_pref", {}))

    def get_portal_rules(self) -> list[dict[str, Any]]:
        return list(self._store.get("portal_rules", []))

    def get_events(self) -> list[MemoryEvent]:
        return list(self._events)

    def clear_mirror(self) -> None:
        # Keep the user's original incoming files and their import queue.
        self._events.clear()
        self._store.update(company_data={}, workflow_pref={}, portal_rules=[], raw_items=[], custom=False)
        for item in self.inbox.values():
            if item.get("status") == "Active":
                item["status"] = "Ready"
        self._save_mirror()

    async def reset_demo(self, *, cold_start: bool | None = None) -> int:
        """Reset event log and re-seed memory store cleanly for repeatable demos."""
        effective_cold_start = self.cold_start_mode if cold_start is None else cold_start
        self._events.clear()
        incoming = self._store.get("incoming", {})
        inbox = self.inbox
        if self.demo_fixtures:
            count = self._seed_mirror_from_dossier(cold_start=effective_cold_start)
        else:
            self._store = dict(company_data={}, workflow_pref={}, portal_rules=[], raw_items=[])
            self._save_mirror()
            count = 0
        for item in inbox.values():
            if item.get("status") == "Active":
                item["status"] = "Ready"
        self._store["inbox"] = inbox
        self._store.update(demo_tag=f"demo:{uuid.uuid4().hex}", incoming=incoming)
        self._save_mirror()
        if self._cloud_active and self._client is not None:
            try:
                if self._bank_initialized:
                    await self._sync_seed_to_cloud()
                else:
                    await self.ensure_initialized()
            except Exception as exc:
                self._offline(exc)
        self._record_event(
            operation="RETAIN",
            layer="synthesis",
            portal_name="system",
            query_or_content=f"reset_demo(cold_start={effective_cold_start})",
            result_summary=f"Reset memory layers with {count} baseline items",
        )
        return count
