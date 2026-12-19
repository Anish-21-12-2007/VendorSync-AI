"""Offline end-to-end checks. All writes use temporary directories."""
import asyncio
import csv
import json
from pathlib import Path
import subprocess
import sys
import os

import pytest
import httpx
from fpdf import FPDF

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from compliance import select_pdf
from test_stack import stack


@pytest.fixture()
def api(tmp_path, monkeypatch):
    monkeypatch.setenv("VENDORSYNC_MANAGED", "1")
    monkeypatch.setenv("VENDORSYNC_DEMO_FIXTURES", "1")
    monkeypatch.setenv("VENDORSYNC_DATA", str(tmp_path))
    monkeypatch.setenv("HINDSIGHT_API_KEY", "")
    monkeypatch.delenv("VENDORSYNC_TOKEN", raising=False)
    import config
    import main
    import ingest
    import receipts
    for module in (config, ingest, receipts):
        monkeypatch.setattr(module, "DATA_DIR", tmp_path)
    monkeypatch.setattr(main, "state", main.AppState())
    (tmp_path / "incoming").mkdir()
    class Client:
        def get(self, path):
            return runner.run(client.get(path))

        def post(self, path, **kwargs):
            return runner.run(client.post(path, **kwargs))

    with asyncio.Runner() as runner:
        client = httpx.AsyncClient(transport=httpx.ASGITransport(app=main.app), base_url="http://testserver")
        try:
            yield Client()
        finally:
            runner.run(client.aclose())
            runner.run(main.state.memory.close())


def test_clean_workspace_never_inherits_fixture_data(api, monkeypatch):
    from main import state
    from hindsight_memory import HindsightMemoryManager
    from dataclasses import replace
    monkeypatch.delenv("VENDORSYNC_DEMO_FIXTURES", raising=False)
    path = state.settings.local_memory_mirror_path.with_name("empty.json")
    clean = HindsightMemoryManager(replace(state.settings, local_memory_mirror_path=path))
    assert clean.get_company_facts() == {}
    assert not clean.get_portal_rules()
    assert not clean._store["workflow_pref"]


def test_three_layers():
    subprocess.run([sys.executable, "test_stage1.py"], cwd=ROOT / "backend", check=True,
                   env={**os.environ, "PYTHONUTF8": "1"})


def test_promote_and_replace(api, tmp_path):
    source = tmp_path / "incoming/company.json"
    source.write_text(json.dumps({"company_profile": {"legal_name": "Example", "bank_details": {"account_number": "001"}}}))
    body = {"filename": source.name}
    assert api.post("/api/ingest-dossier", json=body).is_success
    assert api.get("/api/dossier").json()["facts"]["legal_name"] != "Example"
    assert api.post("/api/dossier/promote-ingest?replace=true", json=body).is_success
    assert api.get("/api/dossier").json()["facts"] == {"legal_name": "Example", "bank_account_number": "001"}
    from main import state
    from hindsight_memory import HindsightMemoryManager
    assert HindsightMemoryManager(state.settings).get_company_facts()["legal_name"] == "Example"
    result = api.post("/api/map-fields", json={"portal_name": "portal-1", "fields": [
        {"name": "vendor_name", "label": "Legal name", "selector": "#vendor_name", "type": "text"}]})
    assert result.json()["mapped_values"]["vendor_name"] == "Example"


def test_auto_csv_pdf_and_scan(api, tmp_path):
    api.post("/api/dossier/auto-promote?enabled=true").raise_for_status()
    source = tmp_path / "incoming/company.csv"
    source.write_text("key,value\ncity,Pune\npan,ABCDE1234F\n")
    api.post("/api/ingest-dossier", json={"filename": source.name}).raise_for_status()
    assert api.get("/api/dossier").json()["facts"]["city"] == "Pune"
    for text in ("", "City: Delhi"):
        pdf = FPDF()
        pdf.add_page()
        if text:
            pdf.set_font("Helvetica", size=12)
            pdf.cell(text=text)
        name = "text.pdf" if text else "scan.pdf"
        pdf.output(str(tmp_path / "incoming" / name))
        reply = api.post("/api/ingest-dossier", json={"filename": name})
        if text:
            assert reply.is_success
            assert api.get("/api/dossier").json()["facts"]["city"] == "Delhi"
        else:
            assert reply.status_code == 422 and "OCR" in reply.text
    assert api.post("/api/ingest-dossier", json={"filename": "../other.json"}).status_code == 400


def test_receipt_history(api, tmp_path):
    import receipts
    packet = dict(portal_name="portal-2", vendor_code="VND-1", success=True, elapsed_seconds=1,
                  questions_asked=2, rejections_recovered=1, fill_ms=12, submitted_fields={"city":"Pune"},
                  learned_rules=["GSTIN"], attachments={"certificate":"gst.pdf"})
    item = receipts.save(packet, "run", "data/receipts")
    path = Path(item["receipt"])
    assert json.loads(path.read_text())["attachments"] == packet["attachments"]
    assert "VND-1" in path.with_suffix(".txt").read_text()
    assert api.get("/api/receipts").json() == [item]
    with (tmp_path / "submissions_history.csv").open() as f:
        assert next(csv.DictReader(f))["vendor_code"] == "VND-1"
    with pytest.raises(ValueError):
        receipts.folder("../outside")


@pytest.mark.parametrize("label,name", [
    ("GST certificate", "GST_Registration"), ("PAN", "PAN_Card"), ("ISO 27001", "ISO27001"),
    ("SOC 2", "SOC_2"), ("Bank letter", "Cancelled_Cheque"), ("W-9", "W9"),
    ("Compliance PDF", "demo-only-fallback")])
def test_attachment(label, name):
    files = [Path(n + ".pdf") for n in ["Cancelled_Cheque","SOC_2","W9","PAN_Card","ISO27001","GST_Registration","demo-only-fallback"]]
    assert select_pdf(files, {"label": label}).stem == name


def test_playwright_harness():
    subprocess.run([ROOT / "automation/.venv312/Scripts/python.exe", "test_harness.py"], cwd=ROOT / "automation",
                   env={**os.environ, "PYTHONUTF8": "1"}, check=True, timeout=60)


def test_hitl():
    with stack() as (_, _, _, env, _):
        subprocess.run([ROOT / "automation/.venv312/Scripts/python.exe", "test_hil.py"],
                       cwd=ROOT / "automation", env=env, check=True, timeout=50)


def test_enterprise_site():
    subprocess.run([ROOT / "automation/.venv312/Scripts/python.exe", "test_website/verify.py"],
                   cwd=ROOT, env={**os.environ, "PYTHONUTF8": "1"}, check=True, timeout=180)


def test_only_unknown_fields_reach_inference(api, monkeypatch):
    from main import state

    class Adapter:
        is_session_active = True
        calls = []

        async def complete_json(self, *, instructions, prompt):
            self.calls.append(json.loads(prompt))
            return {"mapped_values": {"legal_name": "Wrong", "new_alias": "Pune"}}, "mock"

    adapter = Adapter()
    monkeypatch.setattr(state, "llm", adapter)
    known = {"name": "legal_name", "type": "text", "selector": "#legal_name"}
    unknown = {"name": "new_alias", "type": "text", "selector": "#new_alias"}
    assert api.post("/api/map-fields", json={"fields":[known]}).is_success
    assert adapter.calls == []
    mapped = api.post("/api/map-fields", json={"fields":[known,unknown]}).json()["mapped_values"]
    assert len(adapter.calls) == 1
    assert [f["name"] for f in adapter.calls[0]["fields"]] == ["new_alias"]
    assert mapped["legal_name"] == state.memory.get_company_facts()["legal_name"]
    assert mapped["new_alias"] == "Pune"


@pytest.mark.parametrize("provider", ["openai", "anthropic", "gemini"])
def test_cloud_unreachable_uses_local_mapping(provider, monkeypatch, tmp_path):
    from llm_adapter import ChatGptLoginAdapter

    async def offline(*args, **kwargs):
        raise httpx.ConnectError("offline")

    monkeypatch.setenv(provider.upper()+"_API_KEY","synthetic")
    monkeypatch.setattr(httpx.AsyncClient, "post", offline)
    session = tmp_path / "oauth.json"
    client = ChatGptLoginAdapter(session, model="test", provider=provider)
    assert asyncio.run(client.complete_json(instructions="test", prompt="test")) == (None,"local_rule_fallback")
    assert not session.exists()


def test_watcher_cloud_failure_keeps_local_record(api, tmp_path, monkeypatch):
    from main import state
    from dataclasses import replace

    async def unavailable(*args, **kwargs):
        raise httpx.ConnectError("offline")

    monkeypatch.setattr(state,"settings",replace(state.settings,hindsight_api_key="fixture"))
    monkeypatch.setattr(state.memory,"_cloud_active",True)
    monkeypatch.setattr(state.memory,"_client",object())
    monkeypatch.setattr(state.memory,"_send_drop",unavailable)
    path = tmp_path / "incoming/offline.json"
    path.write_text('{"city":"Hubli"}')
    response = api.post("/api/ingest-dossier",json={"filename":path.name})
    assert response.json()["cloud_error"]
    assert response.json()["mode"] == "local_mirror"
    assert api.post("/api/dossier/promote-ingest",json={"filename":path.name}).is_success
    assert api.get("/api/dossier").json()["facts"]["city"] == "Hubli"
    monkeypatch.setattr(state.memory,"_client",None)


def test_runner_credential_scope():
    with stack() as (_, api, _, env, _):
        response = httpx.get(str(api.base_url).rstrip("/")+"/api/test-facts", headers={"X-VendorSync-Web":env["VENDORSYNC_WEB_TOKEN"]})
        assert response.status_code == 200 and set(response.json()) == {"facts","mode"}
        denied = httpx.post(str(api.base_url).rstrip("/")+"/api/reset-demo",headers={"X-VendorSync-Web":env["VENDORSYNC_WEB_TOKEN"]})
        assert denied.status_code == 401
        assert api.post("/api/runs/start",json={"mode":"https://example.org"}).status_code == 422


def test_managed_hindsight_key(tmp_path, monkeypatch):
    import config
    (tmp_path / ".env").write_text("HINDSIGHT_API_KEY=fixture-only\nLLM_PROVIDER=anthropic\n")
    monkeypatch.setattr(config, "BACKEND_DIR", tmp_path)
    monkeypatch.setenv("HINDSIGHT_API_KEY", "")
    monkeypatch.setenv("LLM_PROVIDER", "local")
    monkeypatch.setenv("HINDSIGHT_API_URL", "https://api.hindsight.ai")
    monkeypatch.setenv("VENDORSYNC_HINDSIGHT_ENV", "1")
    assert config.get_settings().hindsight_api_key == "fixture-only"
    assert config.get_settings().llm_provider == "local"
    monkeypatch.setenv("HINDSIGHT_API_URL", "https://example.org")
    assert not config.get_settings().hindsight_api_key
    monkeypatch.setenv("HINDSIGHT_API_URL", "https://api.hindsight.ai")
    monkeypatch.setenv("VENDORSYNC_HINDSIGHT_ENV", "0")
    assert not config.get_settings().hindsight_api_key


def test_retry_on_temporary_cloud_loss(api, monkeypatch):
    from main import state
    from unittest.mock import AsyncMock
    memory = state.memory
    client = AsyncMock()
    client.acreate_bank.side_effect = [TimeoutError(), None]
    client.aretain_batch.return_value.success = True
    monkeypatch.setattr(memory, "_client", client)
    asyncio.run(memory.ensure_initialized())
    assert memory.hindsight_mode == "local_mirror"
    asyncio.run(memory.ensure_initialized())
    assert client.acreate_bank.await_count == 1
    memory._retry_at = 0
    asyncio.run(memory.ensure_initialized())
    assert memory.hindsight_mode == "live_cloud"
    assert client.aretain_batch.await_count == 1


def test_private_receipt_and_api_defaults(monkeypatch):
    import config
    import receipts
    import mapper
    packet = receipts.public_packet(dict(portal_name="kyc", vendor_code="VND-1",
        submitted_fields={"name": "Alex Example", "email": "test@example.test"},
        url="https://example.test/private", attachments={"certificate": "Alex Example.pdf"}))
    assert "Alex" not in str(packet) and "example.test" not in str(packet)
    assert mapper.resolve_canonical_key(field_label="Registered Business Name") == "legal_name"
    assert mapper.resolve_canonical_key(field_label="Official Email Address") == "corporate_email"
    monkeypatch.setenv("LLM_PROVIDER", "chatgpt_login")
    monkeypatch.setenv("GEMINI_API_KEY", "fixture")
    assert config.get_settings().chatgpt_model == "gemini-2.5-flash"
    monkeypatch.delenv("GEMINI_API_KEY")
    monkeypatch.setenv("XAI_API_KEY", "fixture")
    assert config.get_settings().chatgpt_model == "grok-3-mini"
