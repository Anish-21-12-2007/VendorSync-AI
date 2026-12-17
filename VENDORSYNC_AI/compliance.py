from pathlib import Path
import re


def _field_keys(field):
    return [str(field.get(k) or "") for k in ("id", "name", "label", "accept", "title")]


def select_pdf(files, field, suggestion=""):
    def tags(text):
        normalized = re.sub(r"[^a-z0-9]", "", text.lower())
        return {tag for tag, aliases in {
            "gst": ("gst",), "pan": ("pancard", "pancertificate", "pandoc", "pannumber"),
            "iso": ("iso",), "soc": ("soc2", "socii"), "w9": ("w9",),
            "bank": ("bank", "cheque", "checkletter", "voidedcheck"),
        }.items() if any(alias in normalized for alias in aliases)} | (
            {"pan"} if re.search(r"(?<![a-z])pan(?![a-z])", text.lower()) else set())
    wanted = tags(" ".join(_field_keys(field)))
    suggested = Path(str(suggestion)).name.lower()
    matches = [p for p in files if tags(p.stem) & wanted]
    for p in matches or files:
        if p.name.lower() == suggested:
            return p
    if matches:
        return matches[0]
    fallback = next((p for p in files if p.name.startswith("demo-only-")), None)
    if not fallback:
        raise ValueError("No matching compliance document or marked demo fallback")
    print(f"Using demo fallback for {field.get('label')}: {fallback.name}")
    return fallback



