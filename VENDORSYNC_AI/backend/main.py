"""VendorSync AI FastAPI backend with 3-layer Hindsight Memory & ChatGPT Login LLM."""

from __future__ import annotations

import asyncio
import secrets
import hashlib
import os
import logging
import re
from uuid import uuid4
from contextlib import asynccontextmanager
from typing import Any

from fastapi import FastAPI, HTTPException
from ingest import Drop, extract, facts_from
import receipts
from services import HOST
from fastapi.responses import JSONResponse
from fastapi.middleware.cors import CORSMiddleware

from config import get_settings
from excel_ops import create_excel_router
from runs import router as runs_router, runs
from hindsight_memory import (
    LAYER_COMPANY_DATA,
    LAYER_PORTAL_RULE,
    LAYER_WORKFLOW_PREF,
    HindsightMemoryManager,
)
from llm_adapter import ChatGptLoginAdapter
from mapper import diagnose_rejection, map_portal_fields, resolve_canonical_key
from models import (
    HealthResponse,
    LearnAnswerRequest,
    LearnAnswerResponse,
    LearnRejectionRequest,
    LearnRejectionResponse,
    MapFieldsRequest,
    MapFieldsResponse,
    MemoriesLogResponse,
    MetricsResponse,
    PortalMetricItem,
    ResetDemoRequest,
    ResetDemoResponse,
)

logging.basicConfig(
    level=logging.INFO,
    format="%(asctime)s | %(levelname)s | %(name)s | %(message)s",
)
logger = logging.getLogger("vendorsync.api")


class AppState:
    """Mutable runtime container for Hindsight, LLM adapter, and demo metrics."""

    def __init__(self) -> None:
        self.settings = get_settings()
        self.memory = HindsightMemoryManager(self.settings)
        self.llm = ChatGptLoginAdapter(
            session_file=self.settings.chatgpt_session_file,
            model=self.settings.chatgpt_model,
            provider=self.settings.llm_provider,
            ollama_base_url=self.settings.ollama_base_url,
            ollama_model=self.settings.ollama_model,
        )
        # Keyed by portal_name to avoid double counting profile-switch retries.
        self.portal_runs: dict[str, dict[str, Any]] = {}


state = AppState()


@asynccontextmanager
async def lifespan(_app: FastAPI):
    await state.memory.ensure_initialized()
    logger.info(
        "[Startup] VendorSync AI ready | hindsight_mode=%s | bank=%s | llm_provider=%s | chatgpt_session_active=%s",
        state.memory.hindsight_mode,
        state.settings.hindsight_bank_id,
        state.settings.llm_provider,
        state.llm.is_session_active,
    )
    async def reconnect():
        while True:
            await asyncio.sleep(5)
            if state.settings.is_hindsight_cloud_configured and state.memory.hindsight_mode != "live_cloud":
                await state.memory.ensure_initialized()

    retry = asyncio.create_task(reconnect())
    try:
        yield
    finally:
        retry.cancel()
        await asyncio.gather(retry, return_exceptions=True)
        await runs.stop()
        await state.memory.close()


app = FastAPI(
    title="VendorSync AI Backend",
    version="1.0.0",
    description="Zero-touch B2B vendor onboarding agent powered by Hindsight Memory & ChatGPT Login LLM.",
    lifespan=lifespan,
)

app.include_router(runs_router)
app.include_router(create_excel_router(lambda: state.memory))


@app.middleware("http")
async def desktop_boundary(request, call_next):
    web_token = os.getenv("VENDORSYNC_WEB_TOKEN")
    if request.url.path == "/api/test-facts" and request.method == "GET" and web_token and secrets.compare_digest(
            request.headers.get("X-VendorSync-Web", ""), web_token):
        return await call_next(request)
    token = os.getenv("VENDORSYNC_TOKEN")
    if token and not secrets.compare_digest(request.headers.get("X-VendorSync", ""), token):
        # Keep bank, provider, model and desktop capabilities private.
        if (request.method == "GET" and request.url.path == "/api/health"
                and request.client and request.client.host in {"127.0.0.1", "::1", "::ffff:127.0.0.1"}):
            return JSONResponse({"service": "vendorsync-backend", "status": "ok", "hindsight_mode": state.memory.hindsight_mode})
        return JSONResponse({"detail": "Desktop session required"}, status_code=401)
    return await call_next(request)


app.add_middleware(
    CORSMiddleware,
    allow_origins=["http://localhost:5173", "http://127.0.0.1:5173"],
    allow_credentials=True,
    allow_methods=["*"],
    allow_headers=["*"],
)


@app.get("/api/health", response_model=HealthResponse)
async def health() -> HealthResponse:
    return HealthResponse(
        status="ok",
        hindsight_mode=state.memory.hindsight_mode,
        hindsight_bank_id=state.settings.hindsight_bank_id,
        llm_provider=state.settings.llm_provider,
        chatgpt_session_active=state.llm.is_session_active,
        chatgpt_model=state.settings.chatgpt_model,
        cold_start_mode=state.settings.cold_start_mode,
    )


@app.post("/api/map-fields", response_model=MapFieldsResponse)
async def map_fields(req: MapFieldsRequest) -> MapFieldsResponse:
    field_labels = [f.label or f.name or f.id for f in req.fields]
    field_query = f"Onboarding fields for {req.portal_name}: {', '.join(field_labels)}"

    # Query all 3 Hindsight memory layers in parallel + synthesize via reflect.
    company_refs, pref_refs, rule_refs, reflection_summary, desktop = await asyncio.gather(
        state.memory.recall_layer(layer=LAYER_COMPANY_DATA, query=field_query, portal_name=req.portal_name),
        state.memory.recall_layer(
            layer=LAYER_WORKFLOW_PREF,
            query=f"Browser profile, date format, and receipt folder for {req.portal_name}",
            portal_name=req.portal_name,
        ),
        state.memory.recall_layer(
            layer=LAYER_PORTAL_RULE,
            query=f"Validation rules and rejection fixes for {req.portal_name}: {', '.join(field_labels)}",
            portal_name=req.portal_name,
        ),
        state.memory.reflect_for_portal(portal_name=req.portal_name, field_labels=field_labels),
        state.memory.desktop_facts(field_query),
    )
    recalled_memories = [*company_refs, *pref_refs, *rule_refs]

    company_facts = state.memory.get_company_facts()
    workflow_prefs = state.memory.get_workflow_prefs()

    for key, value in desktop.items():
        if key == "preferred_chrome_profile":
            workflow_prefs["profile_name"] = value
        elif not key.startswith("preferred_"):
            canonical = resolve_canonical_key(field_label=key.replace("_", " "))
            if canonical:
                company_facts.setdefault(canonical, value)

    mapped_values, missing_fields, recalled_rules, llm_mode = await map_portal_fields(
        portal_name=req.portal_name,
        fields=req.fields,
        company_facts=company_facts,
        workflow_prefs=workflow_prefs,
        recalled_memories=recalled_memories,
        reflection_summary=reflection_summary,
        llm=state.llm,
    )

    existing = state.portal_runs.get(req.portal_name) or {
        "fields_mapped": 0,
        "missing_fields": 0,
        "human_questions": 0,
        "rejections": 0,
    }
    existing["fields_mapped"] = len(mapped_values)
    existing["missing_fields"] = len(missing_fields)
    state.portal_runs[req.portal_name] = existing

    browser_prefs = {
        "profile_name": workflow_prefs.get("profile_name", "Ops-Admin"),
        "date_format": workflow_prefs.get("date_format", "DD/MM/YYYY"),
        "receipt_folder": workflow_prefs.get("receipt_folder", "data/receipts"),
    }

    return MapFieldsResponse(
        mapped_values=mapped_values,
        missing_fields=missing_fields,
        memories_recalled=recalled_memories,
        browser_prefs=browser_prefs,
        recalled_rules=recalled_rules,
        recalled_rule_count=len(recalled_rules),
        reflection_summary=reflection_summary,
        llm_mode=llm_mode,
        hindsight_mode=state.memory.hindsight_mode,
    )


@app.post("/api/learn-answer", response_model=LearnAnswerResponse)
async def learn_answer(req: LearnAnswerRequest) -> LearnAnswerResponse:
    canonical_key = resolve_canonical_key(
        field_id=req.field_id,
        field_name=req.field_name,
        field_label=req.field_label,
    )
    await state.memory.retain_company_fact(
        canonical_key=canonical_key,
        value=req.answer,
        portal_name=req.portal_name,
        field_label=req.field_label or req.field_name or req.field_id or canonical_key,
        question=req.question,
    )

    run = state.portal_runs.setdefault(
        req.portal_name,
        {"fields_mapped": 0, "missing_fields": 0, "human_questions": 0, "rejections": 0},
    )
    run["human_questions"] += 1
    run["fields_mapped"] += 1

    return LearnAnswerResponse(
        learned=True,
        canonical_key=canonical_key,
        stored_value=req.answer,
        memory_layer=LAYER_COMPANY_DATA,
        hindsight_mode=state.memory.hindsight_mode,
    )


@app.post("/api/learn-rejection", response_model=LearnRejectionResponse)
async def learn_rejection(req: LearnRejectionRequest) -> LearnRejectionResponse:
    company_facts = state.memory.get_company_facts()
    learned_rule, corrected_payload, target_field, canonical_key = await diagnose_rejection(
        portal_name=req.portal_name,
        error_message=req.error_message,
        failed_payload=req.failed_payload,
        company_facts=company_facts,
        llm=state.llm,
    )

    corrected_val = corrected_payload.get(target_field) if target_field else None
    await state.memory.retain_portal_rule(
        portal_name=req.portal_name,
        target_field=target_field,
        error_message=req.error_message,
        learned_rule=learned_rule,
        corrected_value=corrected_val,
    )

    if canonical_key and corrected_val is not None:
        await state.memory.retain_company_fact(
            canonical_key=canonical_key,
            value=corrected_val,
            portal_name=req.portal_name,
            field_label=target_field or canonical_key,
            question=f"Auto-corrected after rejection: {req.error_message}",
        )

    run = state.portal_runs.setdefault(
        req.portal_name,
        {"fields_mapped": 0, "missing_fields": 0, "human_questions": 0, "rejections": 0},
    )
    run["rejections"] += 1

    return LearnRejectionResponse(
        learned_rule=learned_rule,
        corrected_payload=corrected_payload,
        target_field=target_field,
        memory_layer=LAYER_PORTAL_RULE,
        hindsight_mode=state.memory.hindsight_mode,
    )


def sync_supplier():
    runs.hints = state.memory.hints
    runs.receipt_folder = state.memory.get_workflow_prefs().get("receipt_folder")


sync_supplier()
inbox_lock = asyncio.Lock()


@app.get("/api/test-facts")
async def test_facts():
    return {"facts": state.memory.get_company_facts(), "mode": state.memory.hindsight_mode}


@app.get("/api/dossier")
async def dossier():
    return dict(facts=state.memory.get_company_facts(), rules=state.memory.get_portal_rules(),
                inbox=list(state.memory.inbox.values()), auto_promote=state.memory.auto_promote)


@app.post("/api/receipts")
async def standalone_receipt(packet: dict):
    runs.check_free()
    if not packet.get("success") or not re.fullmatch(r"[A-Za-z0-9_-]{1,80}", str(packet.get("vendor_code", ""))) or not re.fullmatch(
            r"[A-Za-z0-9_-]{1,80}", str(packet.get("portal_name", ""))):
        raise HTTPException(422, "Expected a confirmed portal submission")
    return receipts.save(packet, uuid4().hex, runs.receipt_folder)


@app.get("/api/receipts")
async def receipt_list():
    return await asyncio.to_thread(receipts.list_receipts, runs.receipt_folder)


@app.post("/api/dossier/auto-promote")
async def set_auto(enabled: bool):
    state.memory.update_inbox(auto=enabled)
    return {"auto_promote": enabled}


async def activate(item, replace):
    runs.check_free()
    if not item.get("facts"):
        raise HTTPException(422, "No key/value facts found")
    runs.resetting = True
    try:
        await state.memory.promote(item["filename"], item["facts"], replace)
        if replace:
            runs.clear()
            runs.question_curve.clear()
            runs.fill_times.clear()
            state.portal_runs.clear()
        sync_supplier()
        item["status"] = "Active"
        item["cloud_error"] = state.settings.is_hindsight_cloud_configured and state.memory.hindsight_mode != "live_cloud"
        state.memory.update_inbox(item["filename"], item)
    finally:
        runs.resetting = False
    return item


@app.post("/api/dossier/promote-ingest")
async def promote(drop: Drop, replace: bool = False):
    async with inbox_lock:
        item = state.memory.inbox.get(drop.filename)
        if not item:
            raise HTTPException(404, "No such drop")
        return await activate(item, replace)


@app.post("/api/ingest-dossier")
async def ingest_dossier(drop: Drop):
    async with inbox_lock:
        try:
            content = await asyncio.to_thread(extract, drop.filename)
        except HTTPException as exc:
            if exc.status_code in {413, 422}:
                state.memory.update_inbox(drop.filename, dict(filename=drop.filename, status=exc.detail, facts={}))
            raise
        digest = hashlib.sha256(content.encode()).hexdigest()
        old = state.memory.inbox.get(drop.filename, {})
        if digest == old.get("digest") and not old.get("cloud_error"):
            return old
        await state.memory.retain_drop(drop.filename, content, drop.detection_us)
        facts = facts_from(content)
        item = dict(filename=drop.filename, facts=facts, digest=digest, retained=True,
                    status="Ready" if facts else "No key/value facts found", mode=state.memory.hindsight_mode,
                    cloud_error=state.settings.is_hindsight_cloud_configured and state.memory.hindsight_mode != "live_cloud")
        state.memory.update_inbox(drop.filename, item)
        if facts and state.memory.auto_promote and not runs.state["active"] and not runs.resetting:
            await activate(item, False)
        return item


@app.get("/api/memories", response_model=MemoriesLogResponse)
async def get_memories() -> MemoriesLogResponse:
    events = state.memory.get_events()
    counts = {"RECALL": 0, "REFLECT": 0, "RETAIN": 0}
    for ev in events:
        counts[ev.operation] = counts.get(ev.operation, 0) + 1
    return MemoriesLogResponse(
        events=events,
        total_events=len(events),
        hindsight_mode=state.memory.hindsight_mode,
        bank_id=state.settings.hindsight_bank_id,
        counts_by_operation=counts,
    )


@app.get("/api/metrics", response_model=MetricsResponse)
async def get_metrics() -> MetricsResponse:
    # Managed runs count only successful submissions. Preserve the standalone mapping API.
    metrics = runs.metrics if runs.state["run_id"] else state.portal_runs
    portals_completed = len(metrics)
    total_questions = sum(r["human_questions"] for r in metrics.values())
    total_rejections = sum(r["rejections"] for r in metrics.values())
    total_fields = sum(r["fields_mapped"] for r in metrics.values())

    breakdown: list[PortalMetricItem] = []
    total_saved = 0.0
    for pname, r in metrics.items():
        # Baseline manual onboarding ~25s per field; human Q&A/rejection adds ~20s overhead.
        saved = max(0.0, r["fields_mapped"] * 25.0 - r["human_questions"] * 12.0 - r["rejections"] * 15.0)
        total_saved += saved
        breakdown.append(
            PortalMetricItem(
                portal_name=pname,
                fields_mapped=r["fields_mapped"],
                missing_fields=r["missing_fields"],
                human_questions=r["human_questions"],
                rejections=r["rejections"],
                seconds_saved=round(saved, 1),
            )
        )

    return MetricsResponse(
        question_curve=runs.question_curve,
        average_fill_ms=round(sum(runs.fill_times) / max(1, len(runs.fill_times)), 1),
        hours_saved=round(total_saved / 3600, 2),
        portals_completed=portals_completed,
        human_questions_per_portal=round(total_questions / portals_completed, 2) if portals_completed else 0.0,
        rejections_per_portal=round(total_rejections / portals_completed, 2) if portals_completed else 0.0,
        avg_seconds_saved=round(total_saved / portals_completed, 1) if portals_completed else 0.0,
        total_human_questions=total_questions,
        total_rejections=total_rejections,
        total_fields_mapped=total_fields,
        portal_breakdown=breakdown,
    )


@app.post("/api/memory/clear-mirror")
async def clear_memory_mirror():
    runs.check_free()
    state.memory.clear_mirror()
    sync_supplier()
    return {"cleared": True}


@app.post("/api/reset-demo", response_model=ResetDemoResponse)
async def reset_demo(req: ResetDemoRequest | None = None) -> ResetDemoResponse:
    runs.check_free()
    cold_start = req.cold_start if req else None
    runs.resetting = True
    try:
        seeded = await state.memory.reset_demo(cold_start=cold_start)
        sync_supplier()
        runs.question_curve.clear()
        runs.fill_times.clear()
        runs.clear()
    finally:
        runs.resetting = False
    state.portal_runs.clear()
    effective_cold = state.settings.cold_start_mode if cold_start is None else cold_start
    return ResetDemoResponse(
        reset=True,
        cold_start_mode=effective_cold,
        hindsight_mode=state.memory.hindsight_mode,
        seeded_memories=seeded,
    )


@app.get("/api/auth/chatgpt/status")
async def chatgpt_auth_status() -> dict[str, Any]:
    return state.llm.status_summary()


@app.post("/api/auth/chatgpt/login")
async def chatgpt_auth_login() -> dict[str, Any]:
    session = await asyncio.to_thread(state.llm.interactive_login)
    return {
        "authenticated": True,
        "client_id": session.client_id,
        "scopes": session.scopes,
    }


if __name__ == "__main__":
    import uvicorn

    uvicorn.run(app, host=HOST, port=state.settings.backend_port, reload=False)
