"""The JSON packet is authoritative. Keep a compact CSV index for exports."""
import csv
import json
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


def save(result, run_id, preference):
    target = folder(preference)
    target.mkdir(exist_ok=True, parents=True)
    history = get_settings().submissions_history_path
    now = datetime.now(timezone.utc)
    path = target / (now.strftime("%Y%m%dT%H%M%S") + "-" + uuid4().hex + ".json")
    packet = dict(result, timestamp=now.isoformat(), run_id=run_id, receipt=str(path))
    temp = path.with_suffix(".tmp")
    temp.write_text(json.dumps(packet, indent=2, ensure_ascii=False), encoding="utf-8")
    temp.replace(path)
    path.with_suffix(".txt").write_text("\n".join(f"{k}: {v}" for k, v in packet.items()), encoding="utf-8")
    with history.open("a", newline="", encoding="utf-8") as stream:
        writer = csv.DictWriter(stream, fieldnames=COLUMNS)
        if stream.tell() == 0:
            writer.writeheader()
        writer.writerow({k: packet.get(k) for k in COLUMNS})
    return {k: packet.get(k) for k in COLUMNS}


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
