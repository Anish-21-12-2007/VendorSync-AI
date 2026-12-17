"""Read completed drops by basename only. Parse supplier facts for explicit promotion."""
import json
import csv
import re
from pathlib import Path

from fastapi import HTTPException
from pydantic import BaseModel, Field
from pypdf import PdfReader

from config import DATA_DIR


class Drop(BaseModel):
    filename: str = Field(min_length=1, max_length=255)
    detection_us: int | None = Field(default=None, ge=0)


def extract(filename: str) -> str:
    incoming = (DATA_DIR / "incoming").resolve()
    if Path(filename).name != filename or any(c in filename for c in "/\\:\x00"):
        raise HTTPException(400, "Expected a filename in data/incoming")
    path = (incoming / filename).resolve()
    if path.parent != incoming or path.suffix.lower() not in {".pdf", ".json", ".csv"}:
        raise HTTPException(400, "Only JSON, CSV or PDF drops are accepted")
    if not path.is_file():
        raise HTTPException(404, "Drop not found")
    if path.stat().st_size > 10 * 1024 * 1024:
        raise HTTPException(413, "File exceeds 10 MiB")
    try:
        if path.suffix.lower() == ".json":
            obj = json.loads(path.read_text(encoding="utf-8-sig"))
            if not isinstance(obj, (dict, list)) or not obj:
                raise ValueError()
            content = json.dumps(obj, ensure_ascii=False)
        elif path.suffix.lower() == ".csv":
            with path.open(encoding="utf-8-sig", newline="") as f:
                rows = list(csv.DictReader(f))
            if rows and set(rows[0]) == {"key", "value"}:
                rows = [{row["key"]: row["value"] for row in rows}]
            if len(rows) != 1:
                raise HTTPException(422, "CSV needs one supplier row or key,value pairs")
            content = json.dumps(rows[0])
        else:
            content = "\n".join(page.extract_text() or "" for page in PdfReader(path).pages).strip()
            if not content:
                raise HTTPException(422, "Scanned or image-only PDF. Run OCR before import.")
    except HTTPException:
        raise
    except Exception as exc:
        raise HTTPException(422, "Expected a nonempty JSON object, array or text PDF") from exc
    if len(content) > 100_000:
        raise HTTPException(413, "Extracted text exceeds 100,000 characters")
    return content


def facts_from(content):
    from mapper import resolve_canonical_key
    try:
        obj = json.loads(content)
    except ValueError:
        obj = dict(re.findall(r"(?m)^([^:=\n]{1,64})[:=][ \t]*(.+)$", content))
    if isinstance(obj, list):
        obj = obj[0] if len(obj) == 1 else {}
    if not isinstance(obj, dict):
        return {}
    facts = {}

    def visit(source, parent=""):
        for key, value in source.items():
            if key in {"workflow_preferences", "cold_start_subset", "human_answers_for_demo"}:
                continue
            if isinstance(value, dict):
                visit(value, key)
            elif isinstance(value, (str, int, float)) and str(value).strip():
                if parent == "authorized_signatory":
                    key = f"{parent}_{key}"
                if parent == "bank_details" and key in {"account_number", "branch"}:
                    key = "bank_" + key
                key = "payment_terms" if key == "default_payment_terms" else key
                facts[resolve_canonical_key(field_name=key.strip())] = value
    visit(obj)
    return facts
