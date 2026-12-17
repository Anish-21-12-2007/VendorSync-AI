"""End-to-end local test for mapping, upload, rejection learning, and retry."""

from __future__ import annotations

import asyncio
import json
import tempfile
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

from agent_runner import PROJECT_DIR, run_agent


PORTAL_HTML = r"""<!doctype html>
<html><head><meta charset="utf-8"><title>Mock Vendor Portal</title></head>
<body>
  <form id="vendor-form">
    <label for="vendor_name">Vendor legal name</label>
    <input id="vendor_name" name="vendor_name" required>
    <label>GSTIN <input id="gstin" name="gstin" required></label>
    <label for="contact_email">Contact email</label>
    <input id="contact_email" name="contact_email" type="email" required>
    <label for="payment_terms">Payment terms</label>
    <select id="payment_terms" name="payment_terms" required>
      <option value="">Choose terms</option><option value="net30">Net 30</option><option value="net60">Net 60</option>
    </select>
    <label for="supplier_agreement">Supplier agreement</label>
    <input id="supplier_agreement" name="supplier_agreement" type="checkbox" required>
    <label for="certificate">GST certificate</label>
    <input id="certificate" name="certificate" type="file" accept="application/pdf" required>
    <fieldset><legend>Account type</legend>
      <label><input type="radio" name="account_type" value="company" required>Company</label>
      <label><input type="radio" name="account_type" value="individual">Individual</label>
    </fieldset>
    <input name="website" aria-label="Supplier website">
    <textarea name="notes" placeholder="Additional notes"></textarea>
    <button type="submit">Submit</button>
  </form>
  <div id="error-banner" hidden></div>
  <div id="success-banner" hidden></div>
  <script>
    document.querySelector('#vendor-form').addEventListener('submit', (event) => {
      event.preventDefault();
      const error = document.querySelector('#error-banner');
      const success = document.querySelector('#success-banner');
      error.hidden = true; success.hidden = true;
      const gstin = document.querySelector('#gstin').value;
      const accountType = document.querySelector('input[name="account_type"]:checked')?.value;
      const paymentTerms = document.querySelector('#payment_terms').value;
      const agreementChecked = document.querySelector('#supplier_agreement').checked;
      const hasPdf = document.querySelector('#certificate').files.length > 0;
      setTimeout(() => {
        if (/\s/.test(gstin)) {
          error.textContent = 'GSTIN must not contain spaces'; error.hidden = false;
        } else if (accountType !== 'company') {
          error.textContent = 'Account type must be Company'; error.hidden = false;
        } else if (paymentTerms !== 'net30' || !agreementChecked) {
          error.textContent = 'Payment terms and supplier agreement are required'; error.hidden = false;
        } else if (!hasPdf) {
          error.textContent = 'GST certificate PDF is required'; error.hidden = false;
        } else {
          success.textContent = 'Vendor onboarded'; success.hidden = false;
        }
      }, 30);
    });
  </script>
</body></html>"""


class _State:
    def __init__(self) -> None:
        self.calls: list[tuple[str, dict[str, Any]]] = []


def _make_handler(state: _State, is_api: bool) -> type[BaseHTTPRequestHandler]:
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, _format: str, *_args: Any) -> None:
            return

        def _send(self, status: int, value: Any, content_type: str = "application/json") -> None:
            if isinstance(value, str):
                body = value.encode("utf-8")
            else:
                body = json.dumps(value).encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", f"{content_type}; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self) -> None:  # noqa: N802
            if not is_api and self.path == "/portal-1":
                self._send(200, PORTAL_HTML, "text/html")
            else:
                self._send(404, {"error": "not found"})

        def do_POST(self) -> None:  # noqa: N802
            if not is_api:
                self._send(404, {"error": "not found"})
                return
            length = int(self.headers.get("Content-Length", "0"))
            body = json.loads(self.rfile.read(length) or b"{}")
            state.calls.append((self.path, body))
            if self.path == "/api/map-fields":
                self._send(200, {
                    "mapped_values": {
                        "vendor_name": "Apex Corp",
                        "gstin": "29 ABCDE1234F1Z5",
                        "account_type": "company",
                        "payment_terms": "net30",
                        "supplier_agreement": True,
                    },
                    "missing_fields": [{"id": "contact_email", "label": "Contact email"}],
                    "browser_prefs": {"profile_name": "Procurement-Admin"},
                })
            elif self.path == "/api/learn-answer":
                self._send(200, {"learned": True})
            elif self.path == "/api/learn-rejection":
                self._send(200, {"corrected_payload": {"gstin": "29ABCDE1234F1Z5"}})
            else:
                self._send(404, {"error": "unknown endpoint"})

    return Handler


def _start_server(handler: type[BaseHTTPRequestHandler]) -> tuple[ThreadingHTTPServer, threading.Thread]:
    server = ThreadingHTTPServer(("127.0.0.1", 0), handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    return server, thread


async def run_harness() -> int:
    state = _State()
    portal_server, portal_thread = _start_server(_make_handler(state, is_api=False))
    api_server, api_thread = _start_server(_make_handler(state, is_api=True))
    human_questions: list[str] = []

    async def mock_human(question: str) -> str:
        human_questions.append(question)
        return "ap@apex.example"

    try:
        with tempfile.TemporaryDirectory(prefix="vendorsync-test-") as temp:
            root = Path(temp)
            portal_url = f"http://127.0.0.1:{portal_server.server_port}/portal-1"
            api_url = f"http://127.0.0.1:{api_server.server_port}"
            result = await run_agent(
                portal_url,
                "Apex Corp",
                api_base=api_url,
                pdf_dir=PROJECT_DIR / "data" / "pdfs",
                headless=True,
                human_callback=mock_human,
                profile_root=root / "profiles",
            )

        paths = [path for path, _ in state.calls]
        assert result["success"] is True, result
        assert result["scrape_ms"] < 100, result
        assert result["profile_name"] == "Procurement-Admin", result
        assert result["questions_asked"] == 1, result
        assert result["rejections_recovered"] == 1, result
        assert len(human_questions) == 1 and "Contact email" in human_questions[0]
        assert paths.count("/api/map-fields") == 2, paths
        assert paths.count("/api/learn-answer") == 1, paths
        assert paths.count("/api/learn-rejection") == 1, paths
        scraped_fields = next(body["fields"] for path, body in state.calls if path == "/api/map-fields")
        labels = {field["name"]: field["label"] for field in scraped_fields}
        assert labels["vendor_name"] == "Vendor legal name", labels
        assert labels["gstin"] == "GSTIN", labels
        assert labels["website"] == "Supplier website", labels
        assert labels["notes"] == "Additional notes", labels
        field_types = {field["name"]: (field["type"], field["required"]) for field in scraped_fields}
        assert field_types["payment_terms"] == ("select", True), field_types
        assert field_types["supplier_agreement"] == ("checkbox", True), field_types
        reject_call = next(body for path, body in state.calls if path == "/api/learn-rejection")
        assert reject_call["error_message"] == "GSTIN must not contain spaces", reject_call
        assert reject_call["failed_payload"]["gstin"] == "29 ABCDE1234F1Z5", reject_call
        answer_call = next(body for path, body in state.calls if path == "/api/learn-answer")
        assert answer_call["answer"] == "ap@apex.example", answer_call
        print("PASS: Chromium opened, mapped fields were filled, a PDF was uploaded,")
        print("      the missing value was learned, GSTIN rejection was recovered, and retry succeeded.")
        return 0
    finally:
        portal_server.shutdown()
        api_server.shutdown()
        portal_server.server_close()
        api_server.server_close()
        portal_thread.join(timeout=2)
        api_thread.join(timeout=2)


if __name__ == "__main__":
    raise SystemExit(asyncio.run(run_harness()))
