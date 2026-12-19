"""Stage 1 End-to-End Verification for VendorSync AI Backend.

Proves:
  Portal 1 (cold start -> learn answers)
  -> Portal 2 (recall answers -> validation rejection -> learn rejection)
  -> Portal 3 (0 missing fields, auto-formatted values, Hindsight memories recalled)
"""

from __future__ import annotations

import asyncio
import json
import sys
import tempfile
import os

_sandbox = tempfile.TemporaryDirectory()
os.environ.update(VENDORSYNC_MANAGED="1", VENDORSYNC_DEMO_FIXTURES="1", VENDORSYNC_DATA=_sandbox.name, HINDSIGHT_API_KEY="",
                  LLM_PROVIDER="chatgpt_login", HINDSIGHT_BANK_ID="vendorsync-org-bank")
os.environ.pop("VENDORSYNC_TOKEN", None)
from pathlib import Path

import httpx

BACKEND_DIR = Path(__file__).resolve().parent
if str(BACKEND_DIR) not in sys.path:
    sys.path.insert(0, str(BACKEND_DIR))

from main import app, state  # noqa: E402


async def run_stage1_verification() -> None:
    transport = httpx.ASGITransport(app=app)
    async with httpx.AsyncClient(transport=transport, base_url="http://testserver") as client:
        # 0. Reset demo cleanly in cold-start mode
        reset_resp = await client.post("/api/reset-demo", json={"cold_start": True})
        assert reset_resp.status_code == 200, reset_resp.text
        reset_data = reset_resp.json()
        assert reset_data["reset"] is True
        assert reset_data["cold_start_mode"] is True

        health_resp = await client.get("/api/health")
        assert health_resp.status_code == 200, health_resp.text
        health = health_resp.json()
        assert health["status"] == "ok"
        assert health["llm_provider"] == "chatgpt_login"
        assert health["hindsight_bank_id"] == "vendorsync-org-bank"
        print(f"[HEALTH] status={health['status']} hindsight_mode={health['hindsight_mode']} llm={health['llm_provider']}")

        # 1. Portal 1: Cold start -> only legal_name, corporate_email, phone known; missing fields asked & learned
        portal1_fields = [
            {"id": "vendor_name", "name": "vendor_name", "label": "Vendor legal name", "type": "text", "required": True, "selector": "#vendor_name"},
            {"id": "contact_email", "name": "contact_email", "label": "Contact email", "type": "email", "required": True, "selector": "#contact_email"},
            {"id": "phone", "name": "phone", "label": "Phone", "type": "text", "required": True, "selector": "#phone"},
            {"id": "gstin", "name": "gstin", "label": "GSTIN", "type": "text", "required": True, "selector": "#gstin"},
            {"id": "pan", "name": "pan", "label": "PAN Number", "type": "text", "required": True, "selector": "#pan"},
            {"id": "ifsc_code", "name": "ifsc_code", "label": "IFSC Code", "type": "text", "required": True, "selector": "#ifsc_code"},
            {"id": "payment_terms", "name": "payment_terms", "label": "Payment terms", "type": "select", "required": True, "selector": "#payment_terms"},
            {"id": "", "name": "account_type", "label": "Company", "type": "radio", "required": True, "selector": "[data-vendorsync-target='vs-7']"},
            {"id": "", "name": "account_type", "label": "Individual", "type": "radio", "required": False, "selector": "[data-vendorsync-target='vs-8']"},
            {"id": "supplier_agreement", "name": "supplier_agreement", "label": "Supplier agreement", "type": "checkbox", "required": True, "selector": "#supplier_agreement"},
            {"id": "certificate", "name": "certificate", "label": "GST certificate", "type": "file", "required": True, "selector": "#certificate"},
            {"id": "", "name": "notes", "label": "Additional notes", "type": "textarea", "required": False, "selector": "[name='notes']"},
        ]

        p1_map = await client.post("/api/map-fields", json={"portal_name": "portal-1-sap-ariba", "fields": portal1_fields})
        assert p1_map.status_code == 200, p1_map.text
        p1_data = p1_map.json()
        assert p1_data["browser_prefs"]["profile_name"] == "Ops-Admin"
        assert p1_data["mapped_values"]["vendor_name"] == "VayuCloud Technologies Pvt. Ltd."
        assert p1_data["mapped_values"]["contact_email"] == "procurement@vayucloud.in"
        assert p1_data["mapped_values"]["phone"] == "+91-40-4821-9300"

        missing_names_p1 = {m["name"] for m in p1_data["missing_fields"]}
        assert missing_names_p1 == {"gstin", "pan", "ifsc_code", "payment_terms", "account_type", "supplier_agreement"}, missing_names_p1
        print(f"[PORTAL 1] mapped={len(p1_data['mapped_values'])} missing={sorted(missing_names_p1)} profile={p1_data['browser_prefs']['profile_name']}")

        # Human provides missing answers (deliberately enters GSTIN with a space so Portal 2 catches it!)
        human_answers = {
            "gstin": ("GSTIN", "36 AABCV4821K1Z5"),
            "pan": ("PAN Number", "AABCV4821K"),
            "ifsc_code": ("IFSC Code", "HDFC0000512"),
            "payment_terms": ("Payment terms", "net30"),
            "account_type": ("Company", "company"),
            "supplier_agreement": ("Supplier agreement", True),
        }
        for field_key, (label, answer) in human_answers.items():
            learn_resp = await client.post(
                "/api/learn-answer",
                json={
                    "portal_name": "portal-1-sap-ariba",
                    "field_id": field_key,
                    "field_name": field_key,
                    "field_label": label,
                    "question": f"Please provide {label} for VayuCloud Technologies Pvt. Ltd.",
                    "answer": answer,
                },
            )
            assert learn_resp.status_code == 200, learn_resp.text
            assert learn_resp.json()["learned"] is True
        print(f"[LEARN ANSWER] Retained {len(human_answers)} answers into Hindsight Company Data Memory.")

        # 2. Portal 2: Different DOM names -> recalls all answers (0 missing), then hits GSTIN rejection -> learns rule
        portal2_fields = [
            {"id": "company_name", "name": "company_name", "label": "Company Legal Name", "type": "text", "required": True, "selector": "#company_name"},
            {"id": "official_email", "name": "official_email", "label": "Official Email", "type": "email", "required": True, "selector": "#official_email"},
            {"id": "gst_number", "name": "gst_number", "label": "GSTIN", "type": "text", "required": True, "selector": "#gst_number"},
            {"id": "pan_number", "name": "pan_number", "label": "Permanent Account Number (PAN)", "type": "text", "required": True, "selector": "#pan_number"},
            {"id": "bank_ifsc", "name": "bank_ifsc", "label": "IFSC Code", "type": "text", "required": True, "selector": "#bank_ifsc"},
            {"id": "payment_terms", "name": "payment_terms", "label": "Credit Terms", "type": "select", "required": True, "selector": "#payment_terms"},
            {"id": "", "name": "account_type", "label": "Company", "type": "radio", "required": True, "selector": "#acct_company"},
            {"id": "", "name": "account_type", "label": "Individual", "type": "radio", "required": False, "selector": "#acct_ind"},
            {"id": "terms_accepted", "name": "terms_accepted", "label": "Supplier Declaration", "type": "checkbox", "required": True, "selector": "#terms_accepted"},
        ]
        p2_map = await client.post("/api/map-fields", json={"portal_name": "portal-2-coupa", "fields": portal2_fields})
        assert p2_map.status_code == 200, p2_map.text
        p2_data = p2_map.json()
        assert p2_data["missing_fields"] == [], f"Expected 0 missing fields on Portal 2, got {p2_data['missing_fields']}"
        assert p2_data["mapped_values"]["gst_number"] == "36 AABCV4821K1Z5"
        print(f"[PORTAL 2] mapped={len(p2_data['mapped_values'])} missing=0 (submitted gst_number='{p2_data['mapped_values']['gst_number']}')")

        # Simulate Portal 2 rejecting GSTIN with space -> /api/learn-rejection
        rej_resp = await client.post(
            "/api/learn-rejection",
            json={
                "portal_name": "portal-2-coupa",
                "error_message": "GSTIN must be 15 uppercase alphanumeric chars with no spaces",
                "failed_payload": {
                    "company_name": "VayuCloud Technologies Pvt. Ltd.",
                    "gst_number": "36 AABCV4821K1Z5",
                    "pan_number": "AABCV4821K",
                },
            },
        )
        assert rej_resp.status_code == 200, rej_resp.text
        rej_data = rej_resp.json()
        assert rej_data["corrected_payload"] == {"gst_number": "36AABCV4821K1Z5"}, rej_data
        assert "no spaces" in rej_data["learned_rule"].lower(), rej_data
        print(f"[LEARN REJECTION] rule='{rej_data['learned_rule']}' corrected_payload={rej_data['corrected_payload']}")

        # 3. Portal 3: Yet another portal -> 0 missing fields, auto-formatted GSTIN, recalls Hindsight memories across all 3 layers
        portal3_fields = [
            {"id": "legal_entity_name", "name": "legal_entity_name", "label": "Legal Entity Name", "type": "text", "required": True, "selector": "#legal_entity_name"},
            {"id": "vendor_email", "name": "vendor_email", "label": "Procurement Email", "type": "email", "required": True, "selector": "#vendor_email"},
            {"id": "contact_phone", "name": "contact_phone", "label": "Contact Phone", "type": "text", "required": True, "selector": "#contact_phone"},
            {"id": "gstin", "name": "gstin", "label": "GSTIN", "type": "text", "required": True, "selector": "#gstin"},
            {"id": "pan", "name": "pan", "label": "PAN", "type": "text", "required": True, "selector": "#pan"},
            {"id": "ifsc", "name": "ifsc", "label": "IFSC", "type": "text", "required": True, "selector": "#ifsc"},
            {"id": "terms", "name": "terms", "label": "Payment Terms", "type": "select", "required": True, "selector": "#terms"},
            {"id": "", "name": "account_type", "label": "Company", "type": "radio", "required": True, "selector": "#type_company"},
            {"id": "agree_terms", "name": "agree_terms", "label": "Agree Terms", "type": "checkbox", "required": True, "selector": "#agree_terms"},
            {"id": "gst_cert", "name": "gst_cert", "label": "GST Certificate PDF", "type": "file", "required": True, "selector": "#gst_cert"},
        ]
        p3_map = await client.post("/api/map-fields", json={"portal_name": "portal-3-oracle", "fields": portal3_fields})
        assert p3_map.status_code == 200, p3_map.text
        p3_data = p3_map.json()
        assert p3_data["missing_fields"] == [], f"Expected 0 missing fields on Portal 3, got {p3_data['missing_fields']}"
        assert p3_data["mapped_values"]["gstin"] == "36AABCV4821K1Z5", p3_data["mapped_values"]
        assert p3_data["recalled_rule_count"] >= 1, p3_data
        recalled_layers = {m["layer"] for m in p3_data["memories_recalled"]}
        assert recalled_layers == {"company_data", "workflow_pref", "portal_rule"}, recalled_layers
        print(
            f"[PORTAL 3] mapped={len(p3_data['mapped_values'])} missing=0 "
            f"gstin='{p3_data['mapped_values']['gstin']}' recalled_rules={p3_data['recalled_rule_count']} "
            f"layers={sorted(recalled_layers)}"
        )

        # 4. Verify live /api/memories and /api/metrics
        mem_resp = await client.get("/api/memories")
        assert mem_resp.status_code == 200, mem_resp.text
        mem_data = mem_resp.json()
        assert mem_data["counts_by_operation"]["RECALL"] >= 9
        assert mem_data["counts_by_operation"]["REFLECT"] >= 3
        assert mem_data["counts_by_operation"]["RETAIN"] >= 7

        met_resp = await client.get("/api/metrics")
        assert met_resp.status_code == 200, met_resp.text
        met_data = met_resp.json()
        assert met_data["portals_completed"] == 3, met_data
        assert met_data["total_human_questions"] == 6, met_data
        assert met_data["total_rejections"] == 1, met_data
        assert met_data["avg_seconds_saved"] > 0, met_data

        print(f"[MEMORIES] counts={json.dumps(mem_data['counts_by_operation'])} total={mem_data['total_events']}")
        print(
            f"[METRICS] portals_completed={met_data['portals_completed']} "
            f"human_questions_per_portal={met_data['human_questions_per_portal']} "
            f"rejections_per_portal={met_data['rejections_per_portal']} "
            f"avg_seconds_saved={met_data['avg_seconds_saved']}s"
        )
        print("PASS: Stage 1 backend verification succeeded end-to-end!")


async def main() -> None:
    # ASGITransport does not run FastAPI's lifespan shutdown handler.
    try:
        await run_stage1_verification()
    finally:
        await state.memory.close()


if __name__ == "__main__":
    asyncio.run(main())
