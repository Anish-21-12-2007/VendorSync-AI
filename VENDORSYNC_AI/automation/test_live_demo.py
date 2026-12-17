"""Exercise the local dashboard and live Hindsight without resetting existing memory."""
import time
import sys
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from services import API, HOST
import httpx
from playwright.sync_api import sync_playwright


def verify():
    errors = []
    with sync_playwright() as pw, httpx.Client(base_url=API+"/api", timeout=15) as api:
        assert api.get("/health").raise_for_status().json()["hindsight_mode"] == "live_cloud"
        assert not api.get("/runs/status").json()["active"]
        old = {ev["id"] for ev in api.get("/memories").json()["events"]}
        browser = pw.chromium.launch()
        page = browser.new_page(viewport={"width": 1440, "height": 950})
        page.on("pageerror", lambda err: errors.append(str(err)))
        page.on("console", lambda msg: errors.append(msg.text) if msg.type == "error" else None)
        page.goto(f"http://{HOST}:5173")
        assert not page.get_by_role("switch").is_checked()
        page.get_by_role("button", name="Run Full 3-Portal Demo").click()
        deadline = time.monotonic() + 420
        answered = set()
        last = None
        while time.monotonic() < deadline:
            state = api.get("/runs/status").raise_for_status().json()
            step = (state["portal"], state["step"])
            if step != last:
                print(*step, flush=True)
                last = step
            if state["status"] in ("completed", "failed", "stopped"):
                break
            q = state["pending"]
            if q and q["id"] not in answered:
                assert state["portal"] != "portal-3" and q["hint"] is not None, q["key"]
                page.get_by_text(q["question"], exact=True).first.wait_for(timeout=5000)
                if not answered:
                    page.locator("#hil-answer").fill(str(q["hint"]))
                    page.get_by_role("button", name="Submit answer").click()
                else:
                    page.get_by_role("button", name="Use Dossier Hint").click()
                answered.add(q["id"])
            page.wait_for_timeout(150)
        assert state["status"] == "completed", (state["status"], state["error"], errors)
        results = state["results"]
        print(results)
        assert [r["portal_name"] for r in results] == ["portal-1", "portal-2", "portal-3"]
        assert all(r["success"] and r["scrape_ms"] > 0 for r in results)
        assert results[1]["rejections_recovered"] == 1
        assert results[2]["questions_asked"] == results[2]["rejections_recovered"] == 0
        assert state["rejection"]["recovered"] and "GSTIN" in state["rejection"]["message"]
        steps = [entry["step"] for entry in state["history"] if entry["portal"] == "portal-2"]
        assert steps[-5:] == ["rejection_detected", "learning_rule", "retrying", "submitting", "completed"], steps
        events = api.get("/memories").json()["events"]
        assert any(e["id"] not in old and e["operation"] == "RETAIN" and e["portal_name"] == "portal-2"
                   and e["layer"] == "portal_rule" and e["mode"] == "live_cloud"
                   and "GSTIN" in e["query_or_content"] for e in events)
        page.get_by_text("NovaTech · Recovered on retry").wait_for(timeout=5000)
        for width in (1440, 390):
            page.set_viewport_size({"width": width, "height": 900})
            assert page.evaluate("document.documentElement.scrollWidth <= window.innerWidth"), width
        assert not errors, errors
        browser.close()
        print("PASS: live cloud RETAIN, real rejection and retry, zero-touch Vertex, clean dashboard console")


if __name__ == "__main__":
    verify()
