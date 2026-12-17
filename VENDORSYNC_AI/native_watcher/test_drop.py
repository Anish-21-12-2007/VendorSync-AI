"""Exercise initial scan and live notifications with an isolated backend."""
import sys
import ctypes
import re
import time
from pathlib import Path
from uuid import uuid4

from fpdf import FPDF

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root))
from test_stack import stack
counter = ctypes.windll.kernel32.QueryPerformanceCounter
frequency = ctypes.c_longlong()
ctypes.windll.kernel32.QueryPerformanceFrequency(ctypes.byref(frequency))


def check(data, api, log, ext, payload):
    path = data / "incoming" / f"watcher-{uuid4().hex[:10]}.{ext}"
    start = ctypes.c_longlong()
    counter(ctypes.byref(start))
    path.write_bytes(payload)
    try:
        deadline = time.monotonic() + 100
        while time.monotonic() < deadline:
            lines = log.read_text(encoding="utf-8", errors="replace")
            match = re.search(r"qpc=(\d+) " + re.escape(path.name), lines)
            if match and f"HTTP 200 {path.name}" in lines:
                elapsed = (int(match[1]) - start.value) * 1e6 / frequency.value
                events = api.get("/api/memories").raise_for_status().json()["events"]
                event = next(e for e in events if e["query_or_content"] == path.name)
                print(f"{path.name}: {elapsed:.1f} us, HTTP 200, {event['mode']}, {event['source']}")
                assert event["operation"] == "RETAIN" and event["source"] == "cpp_native_watcher"
                assert event["mode"] == api.get("/api/health").json()["hindsight_mode"]
                assert 0 <= elapsed < 5000
                return
            time.sleep(.25)
        raise AssertionError("No successful response for " + path.name)
    finally:
        path.unlink(missing_ok=True)


def verify(*, live=False):
    with stack(live=live) as (data, api, launch, env, services):
        if live:
            assert api.get("/api/health").json()["hindsight_mode"] == "live_cloud"
        (data / "incoming/initial.csv").write_text("legal_name,city\nInitial,Delhi\n")
        log = data / "watcher.log"
        env["VENDORSYNC_TEST_SMALL_BUFFER"] = "1"
        with log.open("wb") as out:
            launch("native_watcher", root / "native_watcher/vendorsync_watcher.exe", out=out)
            for _ in range(60):
                inbox = api.get("/api/dossier").raise_for_status().json()["inbox"]
                if inbox:
                    break
                time.sleep(.1)
            assert inbox and inbox[0]["facts"]["legal_name"] == "Initial", inbox
            print("PASS: startup rescan")
            check(data, api, log, "json", b'{"vendor":"VendorSync fixture","purpose":"Automated watcher verification"}')
            pdf = FPDF()
            pdf.add_page()
            pdf.set_font("Helvetica", size=12)
            pdf.cell(text="City: Hyderabad")
            check(data, api, log, "pdf", pdf.output())
            long_name = "overflow" + "x" * 140 + ".json"
            (data / "incoming" / long_name).write_text('{"city":"Test"}')
            for _ in range(120):
                lines = log.read_text(encoding="utf-8")
                if "Rescan after overflow" in lines and "HTTP 200 " + long_name in lines:
                    break
                time.sleep(.1)
            else:
                raise AssertionError("Overflow did not recover the long file")
            assert long_name in {row["filename"] for row in api.get("/api/dossier").json()["inbox"]}
            print("PASS: forced Windows overflow and recovery rescan")


if __name__ == "__main__":
    verify(live="--live" in sys.argv)
