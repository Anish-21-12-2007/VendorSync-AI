"""Formula-safe two-way Excel Auto-Fill & Document/Photo OCR endpoints for VendorSync AI."""

from __future__ import annotations

import copy
import json
import logging
import re
from pathlib import Path
from typing import Any

from fastapi import APIRouter, File, Form, HTTPException, UploadFile
from pydantic import BaseModel, Field

from config import get_settings
from hindsight_memory import LAYER_COMPANY_DATA, LAYER_PORTAL_RULE
from mapper import resolve_canonical_key
from services import DATA as DATA_DIR

logger = logging.getLogger("vendorsync.excel")

CANONICAL_FIELDS: tuple[str, ...] = (
    "company_legal_name",
    "full_name",
    "email",
    "phone",
    "gstin",
    "pan",
    "city",
    "address",
    "bank_account_number",
    "ifsc_code",
)

EXCEL_HEADER_ALIASES: dict[str, tuple[str, ...]] = {
    "company_legal_name": (
        "company legal name", "legal name", "vendor name", "supplier name",
        "company name", "company", "organization", "business name", "entity name",
    ),
    "full_name": (
        "primary contact", "contact person", "authorized signatory",
        "signatory", "full name", "contact name", "rep name", "name",
    ),
    "email": (
        "business email", "corporate email", "accounts email", "official email",
        "contact email", "vendor email", "email address", "email", "e-mail",
    ),
    "phone": (
        "contact phone", "phone number", "mobile number", "phone",
        "mobile", "telephone", "tel", "contact no",
    ),
    "gstin": (
        "gstin", "gstin / tax id", "gst number", "gst no", "gst id", "gst",
        "tax reg no", "tax registration no", "tax registration number", "tax reg", "tax id",
    ),
    "pan": (
        "pan", "pan / ein", "pan number", "pan no", "permanent account no", "tax pan", "ein",
    ),
    "city": (
        "city", "location", "town", "city / state", "city name",
    ),
    "address": (
        "registered address", "business address", "office address", "address",
        "street address", "principal place of business", "billing address",
    ),
    "bank_account_number": (
        "bank account number", "bank account no", "bank account", "vendor acct",
        "vendor account", "account number", "account no", "acct no", "acct number", "a/c no",
    ),
    "ifsc_code": (
        "ifsc code", "bank ifsc", "ifsc", "ifsc no", "routing code",
    ),
}

GST_STATE_CODES: dict[str, str] = {
    "01": "Jammu & Kashmir", "02": "Himachal Pradesh", "03": "Punjab",
    "04": "Chandigarh", "05": "Uttarakhand", "06": "Haryana",
    "07": "Delhi", "08": "Rajasthan", "09": "Uttar Pradesh",
    "10": "Bihar", "19": "West Bengal", "24": "Gujarat",
    "27": "Maharashtra", "29": "Karnataka", "32": "Kerala",
    "33": "Tamil Nadu", "36": "Telangana", "37": "Andhra Pradesh",
}

GSTIN_RE = re.compile(r"^[0-9]{2}[A-Z]{5}\d{4}[A-Z][A-Z0-9]Z[A-Z0-9]$")
PAN_RE = re.compile(r"^[A-Z]{5}\d{4}[A-Z]$")
IFSC_RE = re.compile(r"^[A-Z]{4}0[A-Z0-9]{6}$")
BANK_RE = re.compile(r"^\d{9,18}$")

_ocr_engine: Any = None


def _get_ocr() -> Any:
    global _ocr_engine
    if _ocr_engine is None:
        from rapidocr_onnxruntime import RapidOCR
        _ocr_engine = RapidOCR()
    return _ocr_engine


def _norm_header(raw: str) -> str:
    return re.sub(r"\s+", " ", re.sub(r"[^a-z0-9/ ]+", " ", (raw or "").lower())).strip()


def _mask_sensitive(key: str, value: str) -> str:
    clean = (value or "").strip()
    if not clean:
        return "(empty)"
    if key == "bank_account_number" and len(clean) > 6:
        return clean[:2] + "•" * min(6, len(clean) - 6) + clean[-4:]
    if key == "ifsc_code" and len(clean) >= 8:
        return clean[:5] + "•••" + clean[-3:]
    if key == "gstin" and len(clean) == 15:
        return clean[:4] + "•••••••" + clean[-4:]
    if key == "pan" and len(clean) == 10:
        return clean[:2] + "•••••" + clean[-3:]
    return clean


def _normalize_to_excel_canonical(raw_key: str) -> str | None:
    norm = _norm_header(raw_key.replace("_", " "))
    if not norm:
        return None
    for canonical, aliases in EXCEL_HEADER_ALIASES.items():
        if norm in aliases or norm == canonical.replace("_", " "):
            return canonical
    # Reuse project mapper for additional synonyms
    mapped = resolve_canonical_key(field_name=raw_key, field_label=raw_key)
    remap = {
        "legal_name": "company_legal_name",
        "authorized_signatory_name": "full_name",
        "corporate_email": "email",
        "registered_address": "address",
    }
    mapped = remap.get(mapped or "", mapped)
    return mapped if mapped in CANONICAL_FIELDS else None


def _strip_think(text: str) -> str:
    cleaned = re.sub(r"<think>.*?</think>", "", text or "", flags=re.S | re.I)
    return re.sub(r"<think>.*$", "", cleaned, flags=re.S | re.I).strip()


def _extract_text_pdf_or_image(data: bytes, filename: str) -> tuple[str, str]:
    ext = Path(filename).suffix.lower()
    if ext == ".pdf":
        import io
        import pdfplumber

        chunks: list[str] = []
        with pdfplumber.open(io.BytesIO(data)) as pdf:
            for page in pdf.pages[:10]:
                text = page.extract_text() or ""
                if text.strip():
                    chunks.append(text)
                for table in page.extract_tables() or []:
                    for row in table:
                        line = " | ".join(str(c).strip() for c in row if c and str(c).strip())
                        if line:
                            chunks.append(line)
        combined = "\n".join(chunks).strip()
        if len(combined) >= 40:
            return combined, "pdfplumber"

        # Scanned PDF fallback: render first 2 pages via pdfplumber image helper -> RapidOCR
        ocr_lines: list[str] = []
        ocr = _get_ocr()
        with pdfplumber.open(io.BytesIO(data)) as pdf:
            for page in pdf.pages[:2]:
                pil_img = page.to_image(resolution=180).original
                import numpy as np
                result, _ = ocr(np.array(pil_img))
                if result:
                    ocr_lines.extend(item[1] for item in result if len(item) >= 2 and item[1])
        return "\n".join(ocr_lines).strip(), "rapidocr-onnxruntime (scanned pdf)"

    # Image photo path (.png / .jpg / .jpeg)
    import io
    import numpy as np
    from PIL import Image

    img = Image.open(io.BytesIO(data)).convert("RGB")
    ocr = _get_ocr()
    result, _ = ocr(np.array(img))
    lines = [item[1] for item in (result or []) if len(item) >= 2 and item[1]]
    return "\n".join(lines).strip(), "rapidocr-onnxruntime"


def _regex_extract_fields(text: str) -> dict[str, str]:
    fields: dict[str, str] = {}
    flat = re.sub(r"\s+", " ", text or "").strip()

    gst = re.search(r"\b([0-9]{2}[A-Z]{5}\d{4}[A-Z][A-Z0-9]Z[A-Z0-9])\b", flat)
    if gst:
        fields["gstin"] = gst.group(1).upper()

    pan = re.search(r"(?i)(?:Permanent\s+Account\s+No\.?\s*\(PAN\)|PAN(?:\s+No\.?)?)\s*[:\-|]?\s*([A-Z]{5}\d{4}[A-Z])\b", flat)
    if pan:
        fields["pan"] = pan.group(1).upper()
    elif "gstin" in fields:
        fields["pan"] = fields["gstin"][2:12]

    ifsc = re.search(r"(?i)IFSC(?:\s+Code)?\s*[:\-|]?\s*([A-Z]{4}0[A-Z0-9]{6})\b", flat)
    if not ifsc:
        ifsc = re.search(r"\b([A-Z]{4}0[A-Z0-9]{6})\b", flat)
    if ifsc:
        fields["ifsc_code"] = ifsc.group(1).upper()

    acct = re.search(r"(?i)(?:A/?C\s*(?:No\.?|Number)|Account\s*(?:No\.?|Number)|Bank\s+Account)\s*[:\-|]?\s*(\d{9,18})\b", flat)
    if acct:
        fields["bank_account_number"] = acct.group(1)

    legal = re.search(
        r"(?i)(?:Account\s+Holder\s+Legal\s+Name|Legal\s+Name|Company\s+Legal\s+Name|Vendor\s+Name)\s*[:\-|]?\s*([A-Z][A-Za-z0-9 &.,'\-()]{3,80}?)(?=\s+(?:Trade\s+Name|Bank\s+Name|Constitution|Account\s+Number|IFSC|CIN|PAN|Certificate|Principal\s+Place|$|\|))",
        flat,
    )
    if not legal:
        legal = re.search(r"(?i)(?:Generated\s+for|For)\s+([A-Z][A-Za-z0-9 &.,'\-()]{3,80}?\b(?:Pvt\.?\s*Ltd\.?|Private\s+Limited|Ltd\.?|LLP|Inc\.?|Corp\.?))", flat)
    if legal:
        fields["company_legal_name"] = legal.group(1).strip(" |:-")

    contact = re.search(r"(?i)(?:Primary\s+Contact|Authorized\s+Signatory|Contact\s+Person)\s*[:\-|]?\s*([A-Z][A-Za-z .\-]{2,50}?)(?=\s+(?:Designation|Email|Phone|GSTIN|PAN|$|\|))", flat)
    if contact:
        fields["full_name"] = contact.group(1).strip(" |:-")

    email = re.search(r"\b([A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,})\b", flat)
    if email:
        fields["email"] = email.group(1)

    phone = re.search(r"(?i)(?:Phone|Mobile|Tel|Contact\s+Phone)\s*[:\-|]?\s*(\+?\d[\d\s\-()]{8,16}\d)", flat)
    if phone:
        fields["phone"] = re.sub(r"\s+", " ", phone.group(1)).strip()

    addr = re.search(r"(?i)(?:Principal\s+Place\s+of\s+Business|Registered\s+Address|Address)\s*[:\-|]?\s*([A-Za-z0-9 ,./\-#]{10,140}?)(?=\s+(?:City\s*/\s*State|Jurisdiction|Date\s+of|Validity|State|GSTIN|PAN|IFSC|$|\|))", flat)
    if addr:
        fields["address"] = re.sub(r"\s+", " ", addr.group(1)).strip(" ,|:-")

    return fields


async def _ollama_json(prompt: str, timeout_s: float = 12.0) -> dict[str, Any]:
    import httpx

    settings = get_settings()
    base = (settings.ollama_base_url or "http://127.0.0.1:11434").rstrip("/")
    if base.endswith("/v1"):
        base = base[:-3]
    model = settings.ollama_model or "qwen3:8b"
    try:
        async with httpx.AsyncClient(timeout=timeout_s) as client:
            resp = await client.post(
                f"{base}/api/generate",
                json={"model": model, "prompt": prompt, "stream": False, "options": {"temperature": 0}},
            )
            if resp.status_code != 200:
                return {}
            raw = _strip_think(resp.json().get("response", ""))
            s, e = raw.find("{"), raw.rfind("}")
            if s >= 0 and e > s:
                parsed = json.loads(raw[s : e + 1])
                return parsed if isinstance(parsed, dict) else {}
    except Exception:
        return {}
    return {}


def run_compliance_checks(
    fields: dict[str, str],
    prior_facts: dict[str, str],
    source_label: str = "Hindsight Cloud",
) -> list[dict[str, Any]]:
    alerts: list[dict[str, Any]] = []
    gstin = (fields.get("gstin") or "").strip()
    pan = (fields.get("pan") or "").strip()
    ifsc = (fields.get("ifsc_code") or "").strip()
    acct = (fields.get("bank_account_number") or "").strip()

    if gstin:
        if GSTIN_RE.match(gstin):
            state = GST_STATE_CODES.get(gstin[:2], f"State {gstin[:2]}")
            alerts.append({
                "severity": "verified",
                "code": "gstin_valid",
                "title": f"GSTIN verified · {gstin[:2]} ({state})",
                "detail": "Valid 15-character uppercase GSTIN format.",
                "field": "gstin",
            })
        else:
            alerts.append({
                "severity": "warning",
                "code": "gstin_format",
                "title": "GSTIN format warning",
                "detail": f"{_mask_sensitive('gstin', gstin)} does not match 15-character GSTIN format.",
                "field": "gstin",
            })

    if pan and gstin and GSTIN_RE.match(gstin):
        if not PAN_RE.match(pan):
            alerts.append({
                "severity": "warning",
                "code": "pan_format",
                "title": "PAN format warning",
                "detail": f"{_mask_sensitive('pan', pan)} does not match ABCDE1234F.",
                "field": "pan",
            })
        elif gstin[2:12].upper() == pan.upper():
            alerts.append({
                "severity": "verified",
                "code": "gstin_pan_match",
                "title": "GSTIN ↔ PAN match verified",
                "detail": f"GSTIN characters 3–12 match PAN ({_mask_sensitive('pan', pan)}).",
                "field": "pan",
            })
        else:
            alerts.append({
                "severity": "high_risk",
                "code": "gstin_pan_mismatch",
                "title": "HIGH RISK: GSTIN ↔ PAN mismatch",
                "detail": f"GSTIN embeds {_mask_sensitive('pan', gstin[2:12])}, differing from PAN {_mask_sensitive('pan', pan)}.",
                "field": "pan",
            })

    if ifsc:
        if IFSC_RE.match(ifsc):
            alerts.append({
                "severity": "verified",
                "code": "ifsc_valid",
                "title": "IFSC format verified",
                "detail": f"Valid 11-character IFSC ({ifsc[:4]} prefix, zero at pos 5).",
                "field": "ifsc_code",
            })
        else:
            alerts.append({
                "severity": "warning",
                "code": "ifsc_format",
                "title": "IFSC format warning",
                "detail": f"{_mask_sensitive('ifsc_code', ifsc)} must match ^[A-Z]{{4}}0[A-Z0-9]{{6}}$.",
                "field": "ifsc_code",
            })

    # Hindsight cross-check for bank/IFSC/GSTIN change (fraud guard!)
    for key, label in [
        ("bank_account_number", "Bank account number"),
        ("ifsc_code", "IFSC code"),
        ("gstin", "GSTIN"),
    ]:
        curr = (fields.get(key) or "").strip().upper().replace(" ", "")
        prev = (prior_facts.get(key) or "").strip().upper().replace(" ", "")
        if curr and prev and curr != prev:
            is_bank = key in {"bank_account_number", "ifsc_code"}
            alerts.insert(0, {
                "severity": "high_risk",
                "code": f"change_{key}",
                "title": (
                    "HIGH RISK: Bank details changed from previously verified record"
                    if is_bank else f"HIGH RISK: {label} changed from previously verified record"
                ),
                "detail": (
                    f"{label} changed from {_mask_sensitive(key, prev)} to {_mask_sensitive(key, curr)} "
                    f"(prior record: {source_label}). Manual review required."
                ),
                "field": key,
            })
    return alerts


def _get_prior_verified_facts(memory: Any) -> dict[str, str]:
    raw = memory.get_company_facts() or {}
    normalized: dict[str, str] = {}
    for k, v in raw.items():
        if not v:
            continue
        ck = _normalize_to_excel_canonical(k)
        if ck:
            normalized[ck] = str(v)
    return normalized


class ExcelInspectRequest(BaseModel):
    path: str
    sheet_name: str | None = None
    use_llm: bool = True


class ExcelFillRequest(BaseModel):
    path: str
    sheet_name: str | None = None
    row: dict[str, str]
    column_mapping: dict[str, str] = Field(default_factory=dict)  # header -> canonical_key
    mode: str = "append"  # "append" | "update"
    allow_duplicate: bool = False


class ExcelRowsRequest(BaseModel):
    path: str
    sheet_name: str | None = None
    offset: int = 0
    limit: int = 25
    column_mapping: dict[str, str] = Field(default_factory=dict)


class CreateSampleExcelRequest(BaseModel):
    path: str | None = None


class CreateBlankExcelRequest(BaseModel):
    name: str = "Vendors.xlsx"
    path: str | None = None
    headers: list[str] | None = None
    sheet_name: str = "Sheet1"


def _read_excel_headers_sample(path: Path, sheet_name: str | None = None) -> tuple[str, list[str], list[list[str]], int]:
    import openpyxl

    wb = openpyxl.load_workbook(str(path), read_only=True, data_only=True)
    try:
        ws = wb[sheet_name] if sheet_name and sheet_name in wb.sheetnames else wb.active
        actual_name = ws.title
        headers: list[str] = []
        samples: list[list[str]] = []
        total_rows = 0
        for idx, row in enumerate(ws.iter_rows(values_only=True)):
            vals = ["" if c is None else str(c).strip() for c in row]
            if idx == 0:
                headers = vals
                # trim trailing empty header columns
                while headers and not headers[-1]:
                    headers.pop()
                continue
            if not any(vals[: max(len(headers), 1)]):
                continue
            total_rows += 1
            if len(samples) < 3:
                samples.append((vals + [""] * len(headers))[: len(headers)])
        return actual_name, headers, samples, total_rows
    finally:
        wb.close()


def _mapping_rule_key(headers: list[str]) -> str:
    sig = "|".join(_norm_header(h) for h in headers if h.strip())
    return "excel_map_" + re.sub(r"[^a-z0-9]+", "_", sig)[:48].strip("_")


async def _recall_excel_mapping(memory: Any, headers: list[str]) -> dict[str, str]:
    learned: dict[str, str] = {}
    rule_key = _mapping_rule_key(headers)
    try:
        refs = await memory.recall_layer(
            layer=LAYER_PORTAL_RULE,
            query=f"excel column mapping {' '.join(headers)}",
            portal_name="excel_autopilot",
        )
        for ref in refs:
            txt = getattr(ref, "text", None) or getattr(ref, "content", None) or ""
            if "EXCEL_MAP_JSON:" not in txt:
                continue
            part = txt.split("EXCEL_MAP_JSON:", 1)[1].strip().splitlines()[0]
            data = json.loads(part)
            if isinstance(data, dict):
                if data.get("rule_key") == rule_key:
                    return {str(k): str(v) for k, v in (data.get("mapping") or {}).items()}
                for k, v in (data.get("mapping") or {}).items():
                    if k in headers and v in CANONICAL_FIELDS:
                        learned.setdefault(k, v)
    except Exception:
        pass
    try:
        for rule in memory.get_portal_rules() if hasattr(memory, "get_portal_rules") else []:
            txt = rule.get("learned_rule", "") if isinstance(rule, dict) else str(rule)
            if "EXCEL_MAP_JSON:" not in txt:
                continue
            part = txt.split("EXCEL_MAP_JSON:", 1)[1].strip().splitlines()[0]
            data = json.loads(part)
            if isinstance(data, dict):
                if data.get("rule_key") == rule_key:
                    return {str(k): str(v) for k, v in (data.get("mapping") or {}).items()}
                for k, v in (data.get("mapping") or {}).items():
                    if k in headers and v in CANONICAL_FIELDS:
                        learned.setdefault(k, v)
    except Exception:
        pass
    return learned


async def _retain_excel_mapping(memory: Any, headers: list[str], mapping: dict[str, str]) -> None:
    clean_map = {h: c for h, c in mapping.items() if h in headers and c in CANONICAL_FIELDS}
    if not clean_map:
        return
    rule_key = _mapping_rule_key(headers)
    payload = json.dumps({"rule_key": rule_key, "mapping": clean_map}, ensure_ascii=False)
    rule_text = f"Excel column mapping learned for headers {list(clean_map.keys())}.\nEXCEL_MAP_JSON:{payload}"
    try:
        await memory.retain_portal_rule(
            portal_name="excel_autopilot",
            target_field=rule_key,
            error_message="excel_header_mapping",
            learned_rule=rule_text,
        )
    except Exception as exc:
        logger.warning("Could not retain Excel column mapping: %s", exc)


def _copy_cell_style(src: Any, dst: Any) -> None:
    if src.has_style:
        dst.font = copy.copy(src.font)
        dst.fill = copy.copy(src.fill)
        dst.border = copy.copy(src.border)
        dst.alignment = copy.copy(src.alignment)
        dst.number_format = src.number_format


def create_excel_router(get_memory_fn: Any) -> APIRouter:
    router = APIRouter(tags=["excel"])

    @router.post("/api/extract-document")
    async def extract_document(
        file: UploadFile | None = File(default=None),
        file_path: str | None = Form(default=None),
        use_llm: bool = Form(default=True),
    ) -> dict[str, Any]:
        if file is not None:
            filename = file.filename or "upload.pdf"
            data = await file.read()
        elif file_path:
            p = Path(file_path).expanduser().resolve()
            if not p.is_file():
                raise HTTPException(status_code=404, detail=f"File not found: {file_path}")
            filename = p.name
            data = p.read_bytes()
        else:
            raise HTTPException(status_code=400, detail="Provide a file upload or file_path.")

        ext = Path(filename).suffix.lower()
        if ext not in {".pdf", ".png", ".jpg", ".jpeg"}:
            raise HTTPException(status_code=400, detail="Unsupported file type. Use .pdf, .png, .jpg, or .jpeg.")

        raw_text, engine = _extract_text_pdf_or_image(data, filename)
        fields = _regex_extract_fields(raw_text)

        if use_llm and raw_text and len(fields) < 5:
            prompt = (
                "Extract vendor fields strictly as a compact JSON object using ONLY these keys: "
                + ", ".join(CANONICAL_FIELDS)
                + ". Omit missing keys. Return JSON only.\n\nDocument text:\n"
                + raw_text[:3000]
            )
            llm_fields = await _ollama_json(prompt, timeout_s=15.0)
            for k, v in llm_fields.items():
                if k in CANONICAL_FIELDS and isinstance(v, str) and v.strip() and k not in fields:
                    fields[k] = v.strip()

        memory = get_memory_fn()
        prior = _get_prior_verified_facts(memory)
        alerts = run_compliance_checks(
            fields, prior, source_label="Hindsight Cloud" if memory.hindsight_mode == "live_cloud" else "Local Mirror"
        )
        has_high_risk = any(a["severity"] == "high_risk" for a in alerts)
        return {
            "filename": filename,
            "engine": engine,
            "text_preview": raw_text[:600],
            "fields": fields,
            "compliance_alerts": alerts,
            "has_high_risk": has_high_risk,
            "hindsight_mode": memory.hindsight_mode,
        }

    @router.post("/api/excel/inspect")
    async def excel_inspect(req: ExcelInspectRequest) -> dict[str, Any]:
        p = Path(req.path).expanduser().resolve()
        if not p.is_file() or p.suffix.lower() != ".xlsx":
            raise HTTPException(status_code=404, detail="Select a valid .xlsx file.")

        sheet_name, headers, sample_rows, total_rows = _read_excel_headers_sample(p, req.sheet_name)
        memory = get_memory_fn()
        learned = await _recall_excel_mapping(memory, headers)

        columns: list[dict[str, Any]] = []
        mapping: dict[str, str] = {}
        unmapped: list[str] = []

        for h in headers:
            if not h.strip():
                continue
            if h in learned:
                canonical = learned[h]
                columns.append({"header": h, "canonical_key": canonical, "source": "hindsight_rule"})
                mapping[h] = canonical
            elif (det := _normalize_to_excel_canonical(h)) is not None:
                columns.append({"header": h, "canonical_key": det, "source": "alias"})
                mapping[h] = det
            elif _norm_header(h) in {"kyc status", "status", "notes", "remarks", "created at", "updated at"}:
                columns.append({"header": h, "canonical_key": "", "source": "skipped"})
            else:
                columns.append({"header": h, "canonical_key": "", "source": "unmapped"})
                unmapped.append(h)

        # Ask Ollama qwen3:8b ONLY about unmapped header strings (never sends sheet rows!)
        if req.use_llm and unmapped:
            prompt = (
                "Map these Excel column headers to canonical vendor field keys ONLY from this list: "
                + ", ".join(CANONICAL_FIELDS)
                + ". Return JSON object {header: canonical_key_or_null}. Headers:\n"
                + json.dumps(unmapped)
            )
            llm_map = await _ollama_json(prompt, timeout_s=10.0)
            for col in columns:
                if col["source"] == "unmapped" and llm_map.get(col["header"]) in CANONICAL_FIELDS:
                    ck = str(llm_map[col["header"]])
                    col["canonical_key"] = ck
                    col["source"] = "ollama_qwen3"
                    mapping[col["header"]] = ck

        return {
            "path": str(p),
            "sheet_name": sheet_name,
            "headers": headers,
            "sample_rows": sample_rows,
            "total_rows": total_rows,
            "columns": columns,
            "column_mapping": mapping,
            "learned_from_hindsight": len(learned) > 0,
            "hindsight_mode": memory.hindsight_mode,
        }

    @router.post("/api/excel/fill")
    async def excel_fill(req: ExcelFillRequest) -> dict[str, Any]:
        import openpyxl

        p = Path(req.path).expanduser().resolve()
        if not p.is_file() or p.suffix.lower() != ".xlsx":
            raise HTTPException(status_code=404, detail="Select a valid .xlsx file.")

        memory = get_memory_fn()
        prior = _get_prior_verified_facts(memory)
        clean_row = {str(k): str(v).strip() for k, v in req.row.items() if v is not None and str(v).strip()}
        alerts = run_compliance_checks(
            clean_row, prior, source_label="Hindsight Cloud" if memory.hindsight_mode == "live_cloud" else "Local Mirror"
        )

        # Load workbook with formulas preserved (data_only=False!)
        wb = openpyxl.load_workbook(str(p), data_only=False)
        try:
            ws = wb[req.sheet_name] if req.sheet_name and req.sheet_name in wb.sheetnames else wb.active
            headers = [("" if ws.cell(1, c).value is None else str(ws.cell(1, c).value).strip()) for c in range(1, ws.max_column + 1)]
            while headers and not headers[-1]:
                headers.pop()

            effective_map = dict(req.column_mapping)
            if not effective_map:
                learned = await _recall_excel_mapping(memory, headers)
                for h in headers:
                    if h in learned:
                        effective_map[h] = learned[h]
                    elif (det := _normalize_to_excel_canonical(h)) is not None:
                        effective_map[h] = det

            # If brand new/empty sheet has no headers yet, auto-create clean headers from incoming row keys!
            if not headers and clean_row:
                default_labels = {
                    "company_legal_name": "Company Legal Name",
                    "full_name": "Primary Contact",
                    "email": "Email",
                    "phone": "Phone",
                    "gstin": "GSTIN",
                    "pan": "PAN",
                    "address": "Address",
                    "bank_account_number": "Bank Account Number",
                    "ifsc_code": "IFSC Code",
                }
                for col_i, k in enumerate(clean_row.keys(), start=1):
                    label = default_labels.get(k, k.replace("_", " ").title())
                    ws.cell(1, col_i, label)
                    headers.append(label)
                    effective_map[label] = k

            header_to_col = {h: idx + 1 for idx, h in enumerate(headers) if h}
            gstin_col = next((header_to_col[h] for h, ck in effective_map.items() if ck == "gstin" and h in header_to_col), None)
            incoming_gstin = (clean_row.get("gstin") or "").upper()

            # Scan existing data rows (only skip trailing summary/footer rows like "TOTAL VENDORS" + "=COUNTA(...)")
            duplicate_row: int | None = None
            last_data_row = 1
            formula_rows_skipped: list[int] = []
            for r in range(2, ws.max_row + 1):
                row_vals = [ws.cell(r, c).value for c in range(1, len(headers) + 1)]
                non_empty = [v for v in row_vals if v is not None and str(v).strip()]
                if not non_empty:
                    continue
                first_str = str(row_vals[0] or "").strip().upper()
                non_formula_count = sum(1 for v in non_empty if not (isinstance(v, str) and v.startswith("=")))
                is_summary_row = (
                    (first_str.startswith("TOTAL") and any(isinstance(v, str) and v.startswith("=") for v in row_vals))
                    or non_formula_count == 0
                )
                if is_summary_row:
                    formula_rows_skipped.append(r)
                    continue
                last_data_row = r
                if gstin_col and incoming_gstin:
                    existing_g = str(ws.cell(r, gstin_col).value or "").strip().upper()
                    if existing_g == incoming_gstin:
                        duplicate_row = r

            if duplicate_row is not None and req.mode == "append" and not req.allow_duplicate:
                return {
                    "ok": False,
                    "duplicate_detected": True,
                    "duplicate_row": duplicate_row,
                    "message": f"Duplicate GSTIN {_mask_sensitive('gstin', incoming_gstin)} already exists on row {duplicate_row}.",
                    "saved_path": str(p),
                    "compliance_alerts": alerts,
                }

            # Choose target row: update existing row or insert before trailing formula rows (never overwrite formulas!)
            if req.mode == "update" and duplicate_row is not None:
                target_row = duplicate_row
                action = "updated"
            else:
                target_row = last_data_row + 1
                # If target_row contains a formula (e.g., Total/COUNTA row right below data), insert a new row cleanly!
                if target_row in formula_rows_skipped:
                    ws.insert_rows(target_row)
                action = "appended"

            style_template_row = last_data_row if last_data_row >= 2 else None
            cells_written = 0
            formulas_preserved = 0
            for header, canonical in effective_map.items():
                col_idx = header_to_col.get(header)
                if not col_idx or canonical not in clean_row:
                    continue
                cell = ws.cell(target_row, col_idx)
                if isinstance(cell.value, str) and cell.value.startswith("="):
                    formulas_preserved += 1
                    continue
                cell.value = clean_row[canonical]
                if style_template_row and style_template_row != target_row:
                    _copy_cell_style(ws.cell(style_template_row, col_idx), cell)
                cells_written += 1

            # Also count formulas still present across workbook for explicit proof
            for r in range(1, ws.max_row + 1):
                for c in range(1, ws.max_column + 1):
                    val = ws.cell(r, c).value
                    if isinstance(val, str) and val.startswith("="):
                        formulas_preserved += 1

            # Save safely; if locked by open Excel, fall back to <name>_updated.xlsx with clear message
            saved_path = p
            fallback_used = False
            locked_message = ""
            try:
                wb.save(str(p))
            except PermissionError:
                saved_path = p.with_name(f"{p.stem}_updated{p.suffix}")
                wb.save(str(saved_path))
                fallback_used = True
                locked_message = f"Excel has {p.name} open/locked — close Excel and click Retry, or open saved copy {saved_path.name}."
        finally:
            wb.close()

        # Persist learned Excel column mapping to Hindsight Cloud / Local Mirror
        await _retain_excel_mapping(memory, headers, effective_map)

        return {
            "ok": True,
            "action": action,
            "row_index": target_row,
            "cells_written": cells_written,
            "formulas_preserved": formulas_preserved,
            "saved_path": str(saved_path),
            "fallback_used": fallback_used,
            "locked_message": locked_message,
            "duplicate_detected": duplicate_row is not None,
            "compliance_alerts": alerts,
            "hindsight_mode": memory.hindsight_mode,
        }

    @router.post("/api/excel/rows")
    async def excel_rows(req: ExcelRowsRequest) -> dict[str, Any]:
        import openpyxl

        p = Path(req.path).expanduser().resolve()
        if not p.is_file() or p.suffix.lower() != ".xlsx":
            raise HTTPException(status_code=404, detail="Select a valid .xlsx file.")

        memory = get_memory_fn()
        wb = openpyxl.load_workbook(str(p), read_only=True, data_only=True)
        try:
            ws = wb[req.sheet_name] if req.sheet_name and req.sheet_name in wb.sheetnames else wb.active
            headers: list[str] = []
            all_rows: list[dict[str, Any]] = []
            effective_map = dict(req.column_mapping)
            for idx, row in enumerate(ws.iter_rows(values_only=True)):
                vals = ["" if c is None else str(c).strip() for c in row]
                if idx == 0:
                    headers = vals
                    while headers and not headers[-1]:
                        headers.pop()
                    if not effective_map:
                        learned = await _recall_excel_mapping(memory, headers)
                        for h in headers:
                            if h in learned:
                                effective_map[h] = learned[h]
                            elif (det := _normalize_to_excel_canonical(h)) is not None:
                                effective_map[h] = det
                    continue
                if not any(vals[: len(headers)]):
                    continue
                raw_dict = {headers[i]: vals[i] if i < len(vals) else "" for i in range(len(headers)) if headers[i]}
                # Skip summary rows like "TOTAL VENDORS"
                if raw_dict and str(next(iter(raw_dict.values()))).upper().startswith("TOTAL"):
                    continue
                canonical_dict: dict[str, str] = {}
                for h, ck in effective_map.items():
                    if h in raw_dict and raw_dict[h]:
                        canonical_dict[ck] = raw_dict[h]
                all_rows.append({"row_index": idx + 1, "raw": raw_dict, "canonical": canonical_dict})
        finally:
            wb.close()

        offset = max(0, req.offset)
        limit = max(1, min(100, req.limit))
        return {
            "path": str(p),
            "headers": headers,
            "column_mapping": effective_map,
            "total": len(all_rows),
            "offset": offset,
            "limit": limit,
            "rows": all_rows[offset : offset + limit],
        }

    @router.post("/api/excel/create-sample")
    async def excel_create_sample(req: CreateSampleExcelRequest) -> dict[str, Any]:
        import openpyxl
        from openpyxl.styles import Font, PatternFill

        settings_data = Path(DATA_DIR)
        target = Path(req.path).expanduser().resolve() if req.path else (settings_data / "Vendor_Master_Sample.xlsx")
        target.parent.mkdir(parents=True, exist_ok=True)

        wb = openpyxl.Workbook()
        ws = wb.active
        ws.title = "Vendors"
        headers = [
            "Vendor Name", "Primary Contact", "Accounts Email", "Phone",
            "Tax Reg No", "PAN", "Registered Address", "Vendor Acct",
            "Bank IFSC", "KYC Status",
        ]
        ws.append(headers)
        header_fill = PatternFill(start_color="1E293B", end_color="1E293B", fill_type="solid")
        header_font = Font(color="FFFFFF", bold=True)
        for col in range(1, len(headers) + 1):
            cell = ws.cell(1, col)
            cell.fill = header_fill
            cell.font = header_font

        ws.append([
            "VayuCloud Technologies Pvt. Ltd.", "Anish Reddy", "finance@vayucloud.example", "+91 40 4821 7700",
            "36AABCV4821K1Z5", "AABCV4821K", "Plot 42, Mindspace IT Park, HITEC City, Hyderabad 500081",
            "50200048192734", "HDFC0000512", '=IF(E2="","Missing GSTIN","Ready")',
        ])
        ws.append([
            "Deccan Robotics LLP", "Priya Nair", "ap@deccanrobotics.example", "+91 80 4099 2211",
            "29AABCD1234F1Z2", "AABCD1234F", "14 Indiranagar 100ft Rd, Bengaluru 560038",
            "91200033445566", "ICIC0000104", '=IF(E3="","Missing GSTIN","Ready")',
        ])
        ws.append(["TOTAL VENDORS", '=COUNTA(A2:A3)', "", "", "", "", "", "", "", ""])

        for col_letter, width in zip("ABCDEFGHIJ", [32, 20, 28, 18, 20, 14, 42, 18, 15, 16]):
            ws.column_dimensions[col_letter].width = width

        wb.save(str(target))
        wb.close()
        return {"ok": True, "path": str(target), "headers": headers, "formula_cells": 3}

    @router.post("/api/excel/create-blank")
    async def excel_create_blank(req: CreateBlankExcelRequest) -> dict[str, Any]:
        import openpyxl
        from openpyxl.styles import Font, PatternFill

        raw_name = (req.name or "Vendors.xlsx").strip()
        if not raw_name.lower().endswith(".xlsx"):
            raw_name += ".xlsx"
        safe_name = re.sub(r'[<>:"/\\|?*]+', "_", raw_name).strip(" ._") or "Vendors.xlsx"
        if not safe_name.lower().endswith(".xlsx"):
            safe_name += ".xlsx"

        if req.path:
            target = Path(req.path).expanduser().resolve()
        else:
            docs_dir = Path.home() / "Documents" / "VendorSyncAI"
            try:
                docs_dir.mkdir(parents=True, exist_ok=True)
                target = docs_dir / safe_name
            except OSError:
                target = Path(DATA_DIR) / safe_name
        target.parent.mkdir(parents=True, exist_ok=True)

        lower = safe_name.lower()
        if req.headers:
            headers = [h.strip() for h in req.headers if h and h.strip()]
        elif "student" in lower or "contact" in lower:
            headers = ["Full Name", "Phone", "Email", "City", "Company / College"]
        else:
            headers = [
                "Company Legal Name", "Primary Contact", "Email", "Phone",
                "GSTIN", "PAN", "Address", "City", "Bank Account Number", "IFSC Code",
            ]

        wb = openpyxl.Workbook()
        ws = wb.active
        ws.title = (req.sheet_name or "Sheet1")[:31]
        ws.append(headers)
        header_fill = PatternFill(start_color="1E293B", end_color="1E293B", fill_type="solid")
        header_font = Font(color="FFFFFF", bold=True)
        for col in range(1, len(headers) + 1):
            c = ws.cell(1, col)
            c.fill = header_fill
            c.font = header_font
            ws.column_dimensions[openpyxl.utils.get_column_letter(col)].width = max(16, min(36, len(headers[col - 1]) + 8))

        wb.save(str(target))
        wb.close()
        return {"ok": True, "path": str(target), "headers": headers}

    return router
