"""Explicit live check. Uses synthetic sample data and a separate Hindsight bank."""
import csv
import json
import sys
import time
from pathlib import Path

import httpx
from playwright.sync_api import sync_playwright, expect

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from test_stack import stack


def run(api, mode, warm):
    started = time.monotonic()
    run_id = api.post("/api/runs/start", json={"mode": mode}).raise_for_status().json()["run_id"]
    seen = set()
    while time.monotonic() - started < 300:
        state = api.get("/api/runs/status").raise_for_status().json()
        assert state["run_id"] == run_id
        if not state["active"]:
            assert state["status"] == "completed", state["error"]
            break
        question = state["pending"]
        if question and question["id"] not in seen:
            assert not warm and question["hint"] is not None, question["key"]
            seen.add(question["id"])
            api.post("/api/runs/answer", json={"question_id": question["id"],
                     "answer": str(question["hint"])}).raise_for_status()
        time.sleep(.15)
    else:
        raise AssertionError("Run timed out")
    results = state["results"]
    counts = [r["questions_asked"] for r in results]
    recovered = sum(r["rejections_recovered"] for r in results)
    print(mode, "warm" if warm else "cold", counts, "recovered", recovered,
          "codes", [r["vendor_code"] for r in results], "seconds", round(time.monotonic()-started,1), flush=True)
    assert len(results) == (3 if mode == "full_demo" else 1)
    assert sum(counts) == len(seen) and bool(seen) != warm
    assert recovered == int(not warm and mode != "kyc")
    assert all(Path(r["receipt"]).with_suffix(".txt").exists() for r in results)
    if mode == "full_demo":
        assert counts[-1] == 0
        assert [r["rejections_recovered"] for r in results] == [0, int(not warm), 0]
    else:
        files = json.loads(Path(results[0]["receipt"]).read_text())["attachments"]
        print("attachments", files, flush=True)
        if mode == "kyc":
            assert "GST" in files["gst_certificate"] and "Cheque" in files["bank_letter"]
        else:
            assert "ISO" in files["iso_certificate"]
    memory = api.get("/api/memories").raise_for_status().json()
    assert memory["hindsight_mode"] == "live_cloud"
    events = memory["events"]
    assert all(e["mode"] == "live_cloud" for e in events)
    assert any(e["operation"] == "RETAIN" and e["layer"] == "company_data" for e in events)
    if mode != "kyc":
        assert any(e["operation"] == "RETAIN" and e["layer"] == "portal_rule" for e in events)
    cloud = [e for e in events if e["source"] == "hindsight_cloud"]
    print("cloud events", [(op,sum(e["operation"]==op for e in cloud)) for op in ["RECALL","REFLECT"]], flush=True)
    if warm:
        assert any(e["operation"] == "REFLECT" for e in cloud)
        assert any(e["operation"] == "RECALL" and e["layer"] == "company_data" for e in cloud)
    return [r["vendor_code"] for r in results]


def verify():
    (ROOT / ".runtime").mkdir(exist_ok=True)
    with stack(live=True) as (data, api, _, _, ports), sync_playwright() as pw:
        health = httpx.get(f"http://localhost:{ports['backend']}/api/health",trust_env=False).raise_for_status().json()
        print("Public health", health, flush=True)
        assert health == {"status":"ok", "hindsight_mode":"live_cloud"}
        errors = []
        browser = pw.chromium.launch()
        page = browser.new_page()
        page.on("pageerror", lambda err: errors.append(str(err)))
        page.on("console", lambda msg: errors.append(msg.text) if msg.type=="error" else None)
        for host in ("127.0.0.1", "localhost"):
            for route in ("", "kyc", "procurement", "inspector"):
                url = f"http://{host}:{ports['website']}/{route}"
                assert page.goto(url).status == 200
                expect(page.locator("#health")).to_contain_text("Connected")
                expect(page.locator("h1")).not_to_be_empty()
                print(url, "200", flush=True)
        codes = []
        for mode in ("kyc", "procurement", "full_demo"):
            api.post("/api/reset-demo", json={"cold_start": True}, timeout=45).raise_for_status()
            for warm in (False, True):
                current = run(api, mode, warm)
                if mode != "full_demo":
                    expect(page.locator("tbody")).to_contain_text(current[0])
                codes.extend(current)
        assert not errors, errors
        assert len(codes) == len(set(codes)) == len(api.get("/api/receipts").json()) == 10
        with (data / "submissions_history.csv").open() as stream:
            assert [row["vendor_code"] for row in csv.DictReader(stream)] == codes
        browser.close()
        print("PASS live_cloud, zero console errors, 10 receipts, 10 CSV rows",flush=True)


if __name__ == "__main__":
    verify()
