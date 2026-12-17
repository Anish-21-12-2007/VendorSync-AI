"""Run with the automation environment. Uses a separate browser for the inspector."""
from pathlib import Path
import csv
import json
import sys
import time
import os

import httpx
from playwright.sync_api import sync_playwright, expect

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from test_stack import stack


def wait_for_run(api, mode):
    start = api.post("/api/runs/start", json={"mode": mode}).raise_for_status().json()
    answered = set()
    end = time.monotonic() + 75
    while time.monotonic() < end:
        state = api.get("/api/runs/status").raise_for_status().json()
        assert state["run_id"] == start["run_id"]
        if not state["active"]:
            assert state["status"] == "completed", (state["error"], state["step"])
            result = state["results"][0]
            assert result["questions_asked"] == len(answered)
            print(mode, "questions", len(answered), "recoveries", result["rejections_recovered"],
                  "confirmation", result["vendor_code"], flush=True)
            return state, result
        pending = state["pending"]
        if pending and pending["id"] not in answered:
            assert pending["hint"] is not None, pending["key"]
            answered.add(pending["id"])
            api.post("/api/runs/answer", json={"question_id": pending["id"],
                                             "answer": str(pending["hint"])}).raise_for_status()
        time.sleep(.12)
    raise AssertionError("Timed out waiting for " + mode)


def verify():
    with stack() as (data, api, _, env, ports), sync_playwright() as pw:
        url = "http://127.0.0.1:" + str(ports["website"])
        errors = []
        browser = pw.chromium.launch()
        page = browser.new_page(viewport={"width": 1440, "height": 980})
        page.on("pageerror", lambda error: errors.append(str(error)))
        page.on("console", lambda message: errors.append(message.text) if message.type == "error" else None)
        for alias in ("localhost", "127.0.0.1", "[::1]", "[::ffff:127.0.0.1]"):
            address = f"http://{alias}:{ports['website']}"
            assert page.goto(address).status == 200
            expect(page.locator("#health")).to_contain_text("Connected")
            assert page.locator("input[type=file]").count() >= 1
        assert httpx.get(url,headers={"Host":"example.org"}).status_code == 403
        assert httpx.get(url,headers={"Host":"localhost:1"}).status_code == 403
        for route in ("", "kyc", "procurement", "inspector"):
            assert page.goto(url + "/" + route).status == 200
            expect(page.locator("#health")).to_contain_text("Connected")
            expect(page.locator("h1")).not_to_be_empty()
            for width in (390, 1440):
                page.set_viewport_size({"width": width, "height": 980})
                assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), route
            if route != "inspector":
                assert page.locator("input[type=file]").count() >= 1
            if os.getenv("VENDORSYNC_CAPTURE") and route:
                page.screenshot(path=str(ROOT / ".runtime" / (route + ".png")), full_page=True)
        print("HTTP 200, desktop and mobile layouts verified", flush=True)
        assert httpx.get(url+"/state").status_code == 403
        headers = {"X-VendorSync-Site": "local"}
        assert httpx.post(url+"/clear", headers={**headers,"Origin":"https://example.org"}).status_code == 403
        api.post("/api/reset-demo", json={"cold_start": True}).raise_for_status()
        cold, first = wait_for_run(api, "procurement")
        assert first["questions_asked"] > 0 and first["rejections_recovered"] == 1
        assert cold["rejection"]["recovered"] and "GSTIN" in cold["rejection"]["message"]
        steps = [event["step"] for event in cold["history"]]
        assert all(step in steps for step in ("waiting_for_human","learning_rule","retrying"))
        events = api.get("/api/memories").json()["events"]
        assert {"company_data","portal_rule"} <= {e["layer"] for e in events if e["operation"]=="RETAIN" and e["portal_name"]=="procurement"}
        assert "po_number" in api.get("/api/dossier").json()["facts"]
        expect(page.locator("tbody")).to_contain_text(first["vendor_code"])
        expect(page.locator("tbody")).to_contain_text("Rejected")
        expect(page.locator("tbody")).to_contain_text("ISO_27001" if list((ROOT/"data/pdfs").glob("ISO_27001*")) else ".pdf")
        _, warm = wait_for_run(api, "procurement")
        assert warm["questions_asked"] == warm["rejections_recovered"] == 0
        expect(page.locator("tbody")).to_contain_text(warm["vendor_code"])
        _, kyc = wait_for_run(api, "kyc")
        _, kyc_warm = wait_for_run(api, "kyc")
        assert kyc_warm["questions_asked"] == 0
        packet = json.loads(Path(kyc["receipt"]).read_text())
        assert set(packet["attachments"]) == {"gst_certificate","bank_letter"}
        if list((ROOT/"data/pdfs").glob("GST_Registration*")):
            assert "GST_Registration" in packet["attachments"]["gst_certificate"]
        if list((ROOT/"data/pdfs").glob("Cancelled_Cheque*")):
            assert "Cancelled_Cheque" in packet["attachments"]["bank_letter"]
        records = httpx.get(url+"/state",headers=headers).raise_for_status().json()["records"]
        assert [r["passed"] for r in records] == [True,True,True,True,False]
        assert {r["code"] for r in records if r["passed"]} == {first["vendor_code"],warm["vendor_code"],kyc["vendor_code"],kyc_warm["vendor_code"]}
        assert all("••••" in r["fields"]["bank_account_number"] for r in records if r["scenario"]=="kyc")
        receipts = api.get("/api/receipts").json()
        assert len(receipts) == 4
        for item in receipts:
            packet = json.loads(Path(item["receipt"]).read_text())
            assert packet["vendor_code"] == item["vendor_code"] and packet["attachments"]
            assert Path(item["receipt"]).with_suffix(".txt").exists()
        with (data / "submissions_history.csv").open() as stream:
            assert [row["vendor_code"] for row in csv.DictReader(stream)] == [first["vendor_code"],warm["vendor_code"],kyc["vendor_code"],kyc_warm["vendor_code"]]
        # Bypass client code to prove the server validates both fields and PDF contents.
        valid = records[2]["fields"]
        for key, value, error in [("phone","invalid","Phone"),("corporate_email","invalid","email"),
                                  ("gst_number","abc","GSTIN"),("po_number","invalid","purchase order"),
                                  ("payment_terms","none","payment terms"),("legal_name","Test","valid PDF")]:
            result = httpx.post(url+"/submit/procurement", headers=headers, data={**valid,key:value},
                                files={"iso_certificate":("test.pdf",b"plain","application/pdf")}).json()
            assert not result["passed"] and error in result["message"], result["message"]
        record = data / "incoming/new.json"
        record.write_text('{"legal_name":"Meridian Test Supply"}')
        api.post("/api/ingest-dossier", json={"filename":record.name}).raise_for_status()
        api.post("/api/dossier/promote-ingest?replace=true", json={"filename":record.name}).raise_for_status()
        expect(page.locator("#facts")).to_contain_text("Meridian Test Supply")
        expect(page.locator("#facts")).not_to_contain_text("po number")
        if os.getenv("VENDORSYNC_CAPTURE"):
            page.screenshot(path=str(ROOT / ".runtime/inspector-live.png"))
        page.get_by_role("button",name="Clear Test Submissions").click()
        expect(page.locator("tbody tr")).to_have_count(0)
        assert len(api.get("/api/receipts").json()) == 4
        assert httpx.get(url+"/state",headers=headers).json()["records"] == []
        assert errors == [], errors
        browser.close()
        print("PASS: inspector, dataset replacement, clear, four receipts, CSV and zero console errors")


if __name__ == "__main__":
    verify()

