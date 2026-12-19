"""VendorSync AI's autonomous browser onboarding loop."""

from __future__ import annotations

import argparse
import asyncio
import inspect
import os
import sys
import time
from pathlib import Path
from typing import Any, Awaitable, Callable
from urllib.parse import urlparse

import httpx
from dotenv import load_dotenv
from rich.console import Console
from rich.prompt import Prompt

from browser_manager import launch_browser, profile_name_from_prefs
from dom_scraper import inspect_portal


AUTOMATION_DIR = Path(__file__).resolve().parent
PROJECT_DIR = AUTOMATION_DIR.parent
sys.path.insert(0, str(PROJECT_DIR))
from compliance import select_pdf
from services import API, PORTALS_URL, HEADERS, DATA, WEBSITE
# The browser and driver do not need the desktop capability.
os.environ.pop("VENDORSYNC_TOKEN", None)
console = Console()
HumanCallback = Callable[[str], str | Awaitable[str]]


def _available_pdfs(pdf_dir: Path) -> list[Path]:
    """Prefer real supplier documents; keep the marked demo as a local fallback."""
    files = list(pdf_dir.glob("*.pdf")) if pdf_dir.exists() else []
    return sorted(files, key=lambda path: (path.name.casefold().startswith("demo-only-"), path.name.casefold()))


def _field_keys(field: dict[str, Any]) -> list[str]:
    return [str(field.get(key, "")).strip() for key in ("id", "name", "selector", "label") if field.get(key)]


def _find_field(fields: list[dict[str, Any]], key: Any) -> dict[str, Any] | None:
    wanted = str(key).strip().casefold()
    return next((field for field in fields if wanted in {item.casefold() for item in _field_keys(field)}), None)


def _normalize_value(value: Any) -> Any:
    if isinstance(value, dict) and "value" in value:
        return value["value"]
    return value


async def apply_values(page: Any, fields: list[dict[str, Any]], values: Any, pdf_dir: Path) -> dict[str, Any]:
    """Apply backend values by field identity and return values actually used."""
    if not isinstance(values, dict):
        values = {}
    applied: dict[str, Any] = {}
    files_applied: set[str] = set()
    for key, raw_value in values.items():
        field = _find_field(fields, key)
        if field is None:
            console.print(f"[yellow]Backend value skipped; no scraped field matches {key!r}[/yellow]")
            continue
        value = _normalize_value(raw_value)
        locator = page.locator(field["selector"])
        if await locator.is_disabled():
            continue
        field_type = field.get("type", "text").lower()
        if field_type == "file":
            files = _available_pdfs(pdf_dir)
            if not files:
                raise FileNotFoundError(f"File input {field.get('label') or field.get('name')!r} needs a PDF in {pdf_dir}")
            applied[key] = str(select_pdf(files, field, value))
            await locator.set_input_files(applied[key])
            files_applied.add(field["selector"])
        elif field_type == "radio":
            radio_options = [
                candidate for candidate in fields
                if candidate.get("type", "").lower() == "radio"
                and candidate.get("name") == field.get("name")
            ] if field.get("name") else [field]
            if isinstance(value, bool):
                if len(radio_options) > 1 and str(key).casefold() == str(field.get("name", "")).casefold():
                    raise ValueError(f"Radio group {field.get('name')!r} needs an option value or label, not a boolean")
                if value:
                    await locator.check()
                    applied[key] = value
                continue
            wanted = str(value).strip().casefold()
            selected = None
            for candidate in radio_options:
                candidate_locator = page.locator(candidate["selector"])
                option_value = (await candidate_locator.input_value()).strip().casefold()
                option_keys = {option_value}
                option_keys.update(item.casefold() for item in _field_keys(candidate))
                if wanted in option_keys:
                    selected = candidate_locator
                    break
            if selected is None:
                raise ValueError(f"No radio option matches {value!r} for {field.get('name') or field.get('label')}")
            await selected.check()
            applied[key] = value
        elif field_type == "checkbox":
            checked = value if isinstance(value, bool) else str(value).strip().casefold() in {"1", "true", "yes", "on"}
            if checked:
                await locator.check()
            else:
                await locator.uncheck()
            applied[key] = checked
        elif field_type == "select":
            wanted = str(value).strip().casefold()
            options = await locator.locator("option").evaluate_all(
                "options => options.map(option => ({value: option.value, label: (option.label || option.textContent || '').trim()}))"
            )
            selected = next(
                (option for option in options if wanted in {str(option["value"]).strip().casefold(), str(option["label"]).strip().casefold()}),
                None,
            )
            if selected is None:
                raise ValueError(f"No select option matches {value!r} for {field.get('name') or field.get('label')}")
            await locator.select_option(value=selected["value"])
            applied[key] = value
        else:
            await locator.fill("" if value is None else str(value))
            applied[key] = value
    # Upload controls are commonly not part of the semantic field mapping.
    # Give each visible file input a configured dummy/supplier PDF regardless.
    files = _available_pdfs(pdf_dir)
    for field in fields:
        if field.get("type", "").lower() != "file" or field["selector"] in files_applied:
            continue
        if await page.locator(field["selector"]).is_disabled():
            continue
        if not files:
            raise FileNotFoundError(f"File input {field.get('label') or field.get('name')!r} needs a PDF in {pdf_dir}")
        await page.locator(field["selector"]).set_input_files(str(select_pdf(files, field)))
        applied[field.get("name") or field.get("id") or field["selector"]] = str(select_pdf(files, field))
    return applied


async def _read_form_payload(page: Any, fields: list[dict[str, Any]]) -> dict[str, Any]:
    # Snapshot all tagged controls in one browser call. Dynamic forms can fall
    # back to the locator path with its normal per-control waits.
    if fields and all(f["selector"].startswith('[data-vendorsync-target="vs-') for f in fields):
        snapshot = await page.evaluate("""fields => {
            const entries = [];
            for (const {selector, key} of fields) {
                const nodes = document.querySelectorAll(selector);
                if (nodes.length !== 1) return null;
                const el = nodes[0];
                if (el.type === 'radio' && !el.checked) continue;
                const value = el.type === 'file' ? (el.files[0]?.name ?? '') :
                              el.type === 'checkbox' ? el.checked : el.value;
                entries.push([key, value]);
            }
            return Object.fromEntries(entries);
        }""", [{"selector": f["selector"], "key": f.get("name") or f.get("id") or f["selector"]}
               for f in fields])
        if snapshot is not None:
            return snapshot
    return await _read_with_locators(page, fields)


async def _read_with_locators(page: Any, fields: list[dict[str, Any]]) -> dict[str, Any]:
    payload: dict[str, Any] = {}
    for field in fields:
        selector = field["selector"]
        locator = page.locator(selector)
        kind = field.get("type", "text").lower()
        if kind == "file":
            payload[field.get("name") or field.get("id") or selector] = await locator.evaluate(
                "el => el.files && el.files.length ? el.files[0].name : ''"
            )
        elif kind in {"checkbox", "radio"}:
            if kind == "radio":
                if await locator.is_checked():
                    payload[field.get("name") or field.get("id") or selector] = await locator.input_value()
            else:
                payload[field.get("name") or field.get("id") or selector] = await locator.is_checked()
        else:
            payload[field.get("name") or field.get("id") or selector] = await locator.input_value()
    return payload


def _missing_to_field(item: Any, fields: list[dict[str, Any]]) -> dict[str, Any] | None:
    if isinstance(item, dict):
        for key in ("id", "field_id", "name", "field_name", "selector", "field", "label"):
            if item.get(key) and (found := _find_field(fields, item[key])):
                return found
        if item.get("label"):
            return {"id": "", "name": "", "selector": "", "label": str(item["label"]), "type": "text"}
    else:
        if found := _find_field(fields, item):
            return found
        return {"id": "", "name": "", "selector": "", "label": str(item), "type": "text"}
    return None


async def ask_human_callback(question: str) -> str:
    """Terminal fallback; Stage 2 can replace this with voice input."""
    return await asyncio.to_thread(Prompt.ask, question)


def _recalled_rule_count(payload: Any) -> int | None:
    """Read optional Hindsight recall metadata without assuming one API shape."""
    count_keys = {"recalled_rule_count", "hindsight_recalled_count", "rules_recalled", "recalled_count"}
    list_keys = {"recalled_rules", "hindsight_rules", "memory_rules", "matched_rules"}

    def visit(value: Any) -> int | None:
        if isinstance(value, dict):
            for key, item in value.items():
                normalized = str(key).casefold()
                if normalized in count_keys and isinstance(item, int) and not isinstance(item, bool):
                    return max(item, 0)
                if normalized in list_keys and isinstance(item, (list, tuple)):
                    return len(item)
            for key in ("hindsight", "memory", "recall", "memory_context"):
                if key in value:
                    found = visit(value[key])
                    if found is not None:
                        return found
        return None

    return visit(payload)


async def _announce(voice_io: Any | None, message: str) -> None:
    """Speak a brief status without letting audio failures stop onboarding."""
    if voice_io is None:
        return
    try:
        await asyncio.to_thread(voice_io.speak, message)
    except Exception as exc:
        console.print(f"[yellow]Voice announcement skipped: {exc}[/yellow]")


def _voice_answer_callback(voice_io: Any) -> HumanCallback:
    async def answer(question: str) -> str:
        try:
            transcript = await asyncio.to_thread(voice_io.ask, question)
            transcript = str(transcript).strip()
            if not transcript:
                raise RuntimeError("No speech was transcribed")
            console.print("[cyan]Voice answer received[/cyan]")
            return transcript
        except Exception as exc:
            console.print(f"[yellow]Voice input unavailable ({exc}); switching to keyboard.[/yellow]")
            return await ask_human_callback(question)

    return answer


async def run_agent(
    portal_url: str,
    company_name: str,
    *,
    portal_name: str | None = None,
    api_base: str = API,
    pdf_dir: Path | None = None,
    headless: bool | None = None,
    human_callback: HumanCallback | None = None,
    profile_root: Path | None = None,
    voice_io: Any | None = None,
    hil: Any | None = None,
    demo_gstin_spacing: bool = False,
) -> dict[str, Any]:
    if not os.getenv("VENDORSYNC_MANAGED"):
        load_dotenv(AUTOMATION_DIR / ".env")
    if os.getenv("VENDORSYNC_DATA"):
        profile_root = DATA / "profiles"
    portal_name = portal_name or (urlparse(portal_url).path.strip("/").split("/")[0] or "portal")
    pdf_dir = pdf_dir or PROJECT_DIR / "data" / "pdfs"
    human_callback = human_callback or ask_human_callback
    started = time.perf_counter()
    questions_asked = 0
    rejections_recovered = 0
    session = None

    async def report(step, **data):
        if hil:
            await hil.emit(step, **data)

    async with httpx.AsyncClient(headers=HEADERS, trust_env=False, base_url=api_base.rstrip("/"), timeout=150 if hil else 30) as client:
        try:
            await report("opening_chrome")
            session = await launch_browser("Ops-Admin", headless=headless, profile_root=profile_root)
            await report("scraping_dom")
            fields, scrape_ms = await inspect_portal(session.page, portal_url)
            if not fields:
                raise RuntimeError(f"No visible form fields found at {portal_url}")
            console.print(f"[cyan]Inspected {len(fields)} fields in {scrape_ms:.1f} ms[/cyan]")

            mapping: dict[str, Any] = {}
            for profile_attempt in range(3):
                await report("recalling_hindsight", scrape_ms=round(scrape_ms, 2))
                response = await client.post("/api/map-fields", json={"portal_name": portal_name, "fields": fields})
                response.raise_for_status()
                mapping = response.json()
                prefs = mapping.get("browser_prefs") if isinstance(mapping, dict) else None
                preferred_profile = profile_name_from_prefs(prefs)
                if preferred_profile == session.profile_name:
                    break
                if profile_attempt == 2:
                    raise RuntimeError("Backend browser profile preference did not stabilize after two switches")
                await session.close()
                await report("opening_chrome")
                session = await launch_browser(preferred_profile, headless=headless, profile_root=profile_root)
                await report("scraping_dom")
                fields, scrape_ms = await inspect_portal(session.page, portal_url)

            recalled = _recalled_rule_count(mapping)
            if recalled:
                await _announce(voice_io, f"Recalled {recalled} rules from Hindsight.")

            mapped_values = mapping.get("mapped_values", {}) if isinstance(mapping, dict) else {}
            await report("filling_fields")
            start_fill = time.perf_counter()
            await apply_values(session.page, fields, mapped_values, pdf_dir)
            fill_ms = round((time.perf_counter() - start_fill) * 1000, 2)
            rules = list(mapping.get("recalled_rules", []))
            missing_fields = mapping.get("missing_fields", []) if isinstance(mapping, dict) else []
            if isinstance(missing_fields, str):
                missing_fields = [missing_fields]
            for missing in missing_fields or []:
                field = _missing_to_field(missing, fields)
                if field is None:
                    raise RuntimeError(f"Backend returned an unrecognized missing field: {missing!r}")
                if not field.get("selector"):
                    raise RuntimeError(
                        f"Backend requested missing field {field.get('label')!r}, but it does not match a visible form control"
                    )
                label = field.get("label") or field.get("name") or field.get("id") or "required value"
                question = f"Please provide {label} for {company_name}"
                key = missing.get("canonical_key") if isinstance(missing, dict) else str(missing)
                answer = hil.ask(question, key) if hil else human_callback(question)
                if inspect.isawaitable(answer):
                    answer = await answer
                questions_asked += 1
                learn_response = await client.post(
                    "/api/learn-answer",
                    json={
                        "portal_name": portal_name,
                        "field_id": field.get("id") or None,
                        "field_name": field.get("name") or None,
                        "field_label": field.get("label") or label,
                        "question": question,
                        "answer": answer,
                    },
                )
                learn_response.raise_for_status()
                await report("filling_fields")
                response_values = {}
                if field.get("selector"):
                    response_values = {field["selector"]: answer}
                else:
                    response_values = {field.get("name") or label: answer}
                await apply_values(session.page, fields, response_values, pdf_dir)

            submit = session.page.locator('button[type="submit"], input[type="submit"]').first
            if await submit.count() == 0:
                submit = session.page.get_by_role("button", name="submit", exact=False).first
            if await submit.count() == 0:
                raise RuntimeError("Could not find a submit button")

            # Exercise the real local validator even with warm memory. Never change the stored input.
            if demo_gstin_spacing and portal_url in {f"{PORTALS_URL}/portal-2", f"{WEBSITE}/procurement"} and not any("gstin" in r.lower() for r in rules):
                gst = session.page.locator("#gst_number")
                raw = await gst.input_value()
                if len(raw) == 15:
                    await gst.fill(raw[:2] + " " + raw[2:])

            for attempt in range(2):
                if attempt > 0:
                    await session.page.evaluate(
                        """() => {
                          window.__vendorsyncRetryFeedbackUpdated = false;
                          window.__vendorsyncRetryObserver?.disconnect();
                          const touchesErrorBanner = (node) => node.nodeType === Node.ELEMENT_NODE &&
                            (node.id === 'error-banner' || Boolean(node.querySelector?.('#error-banner')));
                          window.__vendorsyncRetryObserver = new MutationObserver((records) => {
                            const banner = document.querySelector('#error-banner');
                            const changed = records.some((record) =>
                              (banner && (record.target === banner || banner.contains(record.target))) ||
                              Array.from(record.addedNodes).some(touchesErrorBanner) ||
                              Array.from(record.removedNodes).some(touchesErrorBanner));
                            if (changed) window.__vendorsyncRetryFeedbackUpdated = true;
                          });
                          window.__vendorsyncRetryObserver.observe(document.body, {
                            subtree: true, childList: true, characterData: true,
                            attributes: true, attributeFilter: ['hidden', 'style', 'class']
                          });
                        }"""
                    )
                await report("submitting")
                payload = await _read_form_payload(session.page, fields)
                await submit.click()
                await session.page.wait_for_function(
                    """(isRetry) => {
                      const visible = (selector) => {
                        const el = document.querySelector(selector);
                        return el && el.getClientRects().length > 0 && getComputedStyle(el).visibility !== 'hidden';
                      };
                      return visible('#success-banner') ||
                        (visible('#error-banner') && (!isRetry || window.__vendorsyncRetryFeedbackUpdated));
                    }""",
                    arg=attempt > 0,
                    timeout=15000,
                )
                if attempt > 0:
                    await session.page.evaluate("window.__vendorsyncRetryObserver?.disconnect()")
                success = await session.page.locator("#success-banner").is_visible()
                if success:
                    elapsed = time.perf_counter() - started
                    result = {
                        "success": True,
                        "portal_name": portal_name,
                        "profile_name": session.profile_name,
                        "elapsed_seconds": round(elapsed, 3),
                        "scrape_ms": round(scrape_ms, 2),
                        "questions_asked": questions_asked,
                        "rejections_recovered": rejections_recovered,
                    }
                    code = session.page.locator("#success-banner .vendor-id-code")
                    if await code.count():
                        result.update(vendor_code=(await code.first.inner_text()).strip(),
                                      submitted_fields=payload, learned_rules=rules, fill_ms=fill_ms,
                                      attachments={k: val for k, val in payload.items()
                                                   if isinstance(val, str) and val.lower().endswith(".pdf")})
                    if hil or "vendor_code" in result:
                        result["fields_mapped"] = len(mapped_values) + questions_asked
                    if not hil and "vendor_code" in result and api_base.rstrip("/") == API:
                        (await client.post("/api/receipts", json=result)).raise_for_status()
                    console.print(
                        f"[green]Completed {portal_name} in {elapsed:.2f}s; "
                        f"questions: {questions_asked}; rejections recovered: {rejections_recovered}[/green]"
                    )
                    await _announce(voice_io, f"Portal completed in {elapsed:.1f} seconds.")
                    return result

                error_message = await session.page.locator("#error-banner").inner_text()
                await report("rejection_detected", detail=error_message)
                if attempt == 1:
                    raise RuntimeError(f"Portal rejected the corrected submission: {error_message}")
                failed_payload = await _read_form_payload(session.page, fields)
                await report("learning_rule")
                learn_response = await client.post(
                    "/api/learn-rejection",
                    json={
                        "portal_name": portal_name,
                        "error_message": error_message,
                        "failed_payload": failed_payload,
                    },
                )
                learn_response.raise_for_status()
                rules.append(learn_response.json().get("learned_rule", error_message))
                correction = learn_response.json().get("corrected_payload", {})
                if not isinstance(correction, dict) or not correction:
                    raise RuntimeError("Backend returned an empty corrected_payload")
                await report("retrying")
                await apply_values(session.page, fields, correction, pdf_dir)
                rejections_recovered += 1
                rejection_subject = (
                    "GSTIN formatting rejection"
                    if "gstin" in error_message.casefold()
                    else "portal validation rejection"
                )
                await _announce(
                    voice_io,
                    f"Caught {rejection_subject}, learned the rule, retrying.",
                )

            raise RuntimeError("Submission ended without a success banner")
        finally:
            if session is not None:
                await session.close()


def _parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Automate a VendorSync supplier onboarding portal")
    parser.add_argument("--portal", help="Portal URL")
    parser.add_argument("--portal-name", help="Backend portal identifier (defaults from URL path)")
    parser.add_argument("--name", default="the active supplier", help="Supplier/company name")
    parser.add_argument("--api", default=API, help="Backend API base URL")
    parser.add_argument("--headless", action="store_true", help="Run Chromium without a visible window")
    parser.add_argument("--backend-hil", action="store_true", help="Use a backend-managed dashboard session")
    parser.add_argument("--demo-gstin-spacing", action="store_true", help="Exercise local NovaTech GSTIN recovery")
    parser.add_argument("--standalone-test", action="store_true", help="Run the local mock portal/API end-to-end")
    voice_group = parser.add_mutually_exclusive_group()
    voice_group.add_argument("--voice", dest="voice", action="store_true", help="Enable optional local Kokoro and Whisper voice I/O")
    voice_group.add_argument("--no-local-voice", dest="voice", action="store_false", help="Use terminal text input (the default)")
    parser.set_defaults(voice=False)
    return parser.parse_args(argv)


async def _main_async(args: argparse.Namespace) -> int:
    if args.standalone_test:
        from test_harness import run_harness

        return await run_harness()
    if not args.portal:
        raise SystemExit("--portal is required unless --standalone-test is used")
    voice_io = None
    human_callback = None
    if args.voice:
        # This module has no heavyweight imports at module scope; models load
        # only after the first spoken question or status announcement.
        from voice.voice_io import VoiceIO

        voice_io = VoiceIO()
        human_callback = _voice_answer_callback(voice_io)
    if args.backend_hil:
        from backend_hil import BackendHil

        token = os.environ.pop("VENDORSYNC_RUN_TOKEN", None)
        async with httpx.AsyncClient(headers=HEADERS, trust_env=False, base_url=args.api, timeout=10) as client:
            if not token:
                mode = urlparse(args.portal).path.strip("/")
                registration = await client.post("/api/runs/attach", json={"mode": mode, "voice": args.voice})
                registration.raise_for_status()
                token = registration.json()["token"]
            client.headers["X-Runner"] = token
            hil = BackendHil(client, voice_io)
            await hil.run(run_agent(
                args.portal, args.name, portal_name=args.portal_name, api_base=args.api,
                headless=True if args.headless else None, voice_io=voice_io, hil=hil,
                demo_gstin_spacing=args.demo_gstin_spacing,
            ))
        return 0
    await run_agent(
        args.portal,
        args.name,
        portal_name=args.portal_name,
        api_base=args.api,
        headless=True if args.headless else None,
        human_callback=human_callback,
        voice_io=voice_io,
    )
    return 0


def main(argv: list[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        return asyncio.run(_main_async(args))
    except KeyboardInterrupt:
        console.print("\n[yellow]Stopped by user[/yellow]")
        return 130
    except Exception as exc:
        console.print(f"[red]Automation failed: {type(exc).__name__}[/red]")
        return 1


if __name__ == "__main__":
    sys.exit(main())
