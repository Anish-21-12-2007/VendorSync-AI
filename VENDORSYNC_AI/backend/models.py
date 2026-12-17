"""Pydantic schemas for VendorSync AI FastAPI endpoints."""

from __future__ import annotations

from typing import Any

from pydantic import BaseModel, Field


class FormField(BaseModel):
    """DOM form control descriptor produced by automation/dom_scraper.py."""

    id: str = ""
    name: str = ""
    label: str = ""
    type: str = "text"
    required: bool = False
    selector: str = ""


class MapFieldsRequest(BaseModel):
    """Request payload for POST /api/map-fields."""

    portal_name: str = "portal"
    fields: list[FormField]
    company_name: str | None = None
    portal_url: str | None = None


class MemoryReference(BaseModel):
    """Compact summary of a recalled Hindsight memory or reflection."""

    layer: str
    content: str
    source: str = "hindsight_cloud"
    score: float | None = None
    tags: list[str] = Field(default_factory=list)


class MapFieldsResponse(BaseModel):
    """Response payload matching automation/agent_runner.py contract."""

    mapped_values: dict[str, Any]
    missing_fields: list[dict[str, Any]]
    memories_recalled: list[MemoryReference]
    browser_prefs: dict[str, Any]
    recalled_rules: list[str] = Field(default_factory=list)
    recalled_rule_count: int = 0
    reflection_summary: str = ""
    llm_mode: str = "local_rule_fallback"
    hindsight_mode: str = "offline_mirror"


class LearnAnswerRequest(BaseModel):
    """Request payload for POST /api/learn-answer."""

    portal_name: str = "portal"
    field_id: str | None = None
    field_name: str | None = None
    field_label: str = ""
    question: str = ""
    answer: Any


class LearnAnswerResponse(BaseModel):
    """Response payload for POST /api/learn-answer."""

    learned: bool = True
    canonical_key: str
    stored_value: Any
    memory_layer: str = "company_data"
    hindsight_mode: str


class LearnRejectionRequest(BaseModel):
    """Request payload for POST /api/learn-rejection."""

    portal_name: str = "portal"
    error_message: str
    failed_payload: dict[str, Any] = Field(default_factory=dict)


class LearnRejectionResponse(BaseModel):
    """Response payload for POST /api/learn-rejection."""

    learned_rule: str
    corrected_payload: dict[str, Any]
    target_field: str | None = None
    memory_layer: str = "portal_rule"
    hindsight_mode: str


class MemoryEvent(BaseModel):
    """Live telemetry entry for RECALL / REFLECT / RETAIN events."""

    id: str
    source: str | None = None
    timestamp: str
    operation: str  # RECALL | REFLECT | RETAIN
    layer: str  # company_data | workflow_pref | portal_rule | synthesis
    portal_name: str | None = None
    query_or_content: str
    result_summary: str
    mode: str  # live_cloud | local_mirror


class MemoriesLogResponse(BaseModel):
    """Response payload for GET /api/memories."""

    events: list[MemoryEvent]
    total_events: int
    hindsight_mode: str
    bank_id: str
    counts_by_operation: dict[str, int]


class PortalMetricItem(BaseModel):
    """Per-portal telemetry breakdown."""

    portal_name: str
    fields_mapped: int
    missing_fields: int
    human_questions: int
    rejections: int
    seconds_saved: float


class MetricsResponse(BaseModel):
    """Response payload for GET /api/metrics."""

    question_curve: list[int] = Field(default_factory=list)
    average_fill_ms: float = 0
    hours_saved: float = 0
    portals_completed: int
    human_questions_per_portal: float
    rejections_per_portal: float
    avg_seconds_saved: float
    total_human_questions: int
    total_rejections: int
    total_fields_mapped: int
    portal_breakdown: list[PortalMetricItem] = Field(default_factory=list)


class ResetDemoRequest(BaseModel):
    """Optional configuration when resetting the demo state."""

    cold_start: bool | None = None


class ResetDemoResponse(BaseModel):
    """Response payload for POST /api/reset-demo."""

    reset: bool = True
    cold_start_mode: bool
    hindsight_mode: str
    seeded_memories: int


class HealthResponse(BaseModel):
    """Response payload for GET /api/health."""

    status: str = "ok"
    service: str = "vendorsync-backend"
    hindsight_mode: str
    hindsight_bank_id: str
    llm_provider: str
    chatgpt_session_active: bool
    chatgpt_model: str
    cold_start_mode: bool
