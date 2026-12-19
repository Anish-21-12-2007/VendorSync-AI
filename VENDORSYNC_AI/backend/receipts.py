"""The JSON packet is authoritative. Keep a compact CSV index for exports."""
import csv
import json
import re
from datetime import datetime, timezone
from pathlib import Path
from uuid import uuid4

from config import DATA_DIR, get_settings

COLUMNS = ("timestamp", "portal_name", "vendor_code", "elapsed_seconds", "questions_asked",
           "rejections_recovered", "fill_ms", "run_id", "receipt")


def folder(preference):
    relative = Path(preference or "data/receipts")
    if relative.parts and relative.parts[0] == "data":
        relative = Path(*relative.parts[1:])
    path = (DATA_DIR / relative).resolve()
    if not path.is_relative_to(DATA_DIR):
        raise ValueError("Receipt folder must be inside the supplier data directory")
    return path


def public_packet(result):
    """Keep measurements and receipt IDs. Omit answers, free text and source paths."""
    packet = {k: result[k] for k in (*COLUMNS, "success", "scrape_ms", "fields_mapped")
              if isinstance(result.get(k), (int, float, bool))}
    for key in ("portal_name", "vendor_code"):
        value = str(result.get(key, ""))
        packet[key] = value if re.fullmatch(r"(?:portal-\d+|kyc|procurement|[A-Z]{2,10}-[A-Za-z0-9-]{1,48})", value) else "[private]"
    packet["submitted_fields"] = {k: "[private]" for k in (result.get("submitted_fields") or {})
                                  if re.fullmatch(r"[a-z][a-z0-9_]{0,60}", k)}
    packet["learned_rule_count"] = len(result.get("learned_rules") or [])
    attachments = {}
    for field, path in (result.get("attachments") or {}).items():
        if not re.fullmatch(r"[a-z][a-z0-9_]{0,60}", field):
            continue
        match = re.match(r"(?i)^(GST_Registration|Cancelled_Cheque|ISO|gst|demo-only-vendor-document)", Path(str(path)).name)
        attachments[field] = (match.group(1) if match else "document") + ".pdf"
    packet["attachments"] = attachments
    return packet


def save(result, run_id, preference):
    target = folder(preference)
    target.mkdir(exist_ok=True, parents=True)
    history = get_settings().submissions_history_path
    now = datetime.now(timezone.utc)
    path = target / (now.strftime("%Y%m%dT%H%M%S") + "-" + uuid4().hex + ".json")
    packet = dict(public_packet(result), timestamp=now.isoformat(), run_id=run_id, receipt=path.name)
    temp = path.with_suffix(".tmp")
    temp.write_text(json.dumps(packet, indent=2, ensure_ascii=False), encoding="utf-8")
    temp.replace(path)
    path.with_suffix(".txt").write_text("\n".join(f"{k}: {v}" for k, v in packet.items()), encoding="utf-8")
    with history.open("a", newline="", encoding="utf-8") as stream:
        writer = csv.DictWriter(stream, fieldnames=COLUMNS)
        if stream.tell() == 0:
            writer.writeheader()
        writer.writerow({k: packet.get(k) for k in COLUMNS})
    return {**{k: packet.get(k) for k in COLUMNS}, "receipt": str(path)}


def list_receipts(preference):
    items = []
    for path in sorted(folder(preference).glob("*.json"), reverse=True):
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
            if isinstance(data, dict) and data.get("success") and not path.is_symlink():
                items.append({**{k: data.get(k) for k in COLUMNS}, "receipt": str(path)})
        except (ValueError, OSError):
            continue
    return items
