"""End-to-end tests for two-way Excel Auto-Fill, pdfplumber, RapidOCR, formulas, and Hindsight column learning."""

from __future__ import annotations

import os
from pathlib import Path
from unittest.mock import patch

import openpyxl
from fastapi.testclient import TestClient
from PIL import Image, ImageDraw, ImageFont

import excel_ops


def _make_client(tmp_path: Path):
    os.environ["VENDORSYNC_DATA"] = str(tmp_path)
    os.environ["VENDORSYNC_HINDSIGHT_ENV"] = "0"
    os.environ["LLM_PROVIDER"] = "local"
    import main as backend_main

    # Swap memory manager to isolated temp mirror so live cloud bank stays spotless
    from config import get_settings
    from hindsight_memory import HindsightMemoryManager

    settings = get_settings()
    iso_settings = settings.__class__(**{
        **settings.__dict__,
        "hindsight_api_key": "",
        "local_memory_mirror_path": tmp_path / ".test_excel_mirror.json",
    })
    backend_main.state.memory = HindsightMemoryManager(iso_settings)
    return TestClient(backend_main.app), backend_main.state.memory


def _make_cheque_photo(dest: Path) -> Path:
    img = Image.new("RGB", (920, 320), "white")
    draw = ImageDraw.Draw(img)
    try:
        font = ImageFont.truetype("arial.ttf", 26)
        small = ImageFont.truetype("arial.ttf", 20)
    except Exception:
        font = ImageFont.load_default()
        small = font
    draw.rectangle([10, 10, 910, 310], outline=(30, 41, 59), width=3)
    draw.text((35, 30), "HDFC BANK LTD - CANCELLED CHEQUE", fill=(15, 23, 42), font=font)
    draw.text((35, 90), "Legal Name: Deccan Cloud Systems Pvt Ltd", fill=(15, 23, 42), font=small)
    draw.text((35, 135), "A/C No: 50200077889911", fill=(15, 23, 42), font=small)
    draw.text((35, 180), "IFSC: HDFC0001234", fill=(15, 23, 42), font=small)
    draw.text((35, 225), "GSTIN: 36AABCD4567K1Z9", fill=(15, 23, 42), font=small)
    img.save(dest)
    return dest


def test_pdf_and_photo_extract_with_compliance(tmp_path: Path):
    client, memory = _make_client(tmp_path)
    pdf_dir = Path(__file__).resolve().parent.parent / "data" / "pdfs"

    # 1. Digital PDF via pdfplumber
    gst_pdf = pdf_dir / "GST_Registration_VayuCloud.pdf"
    r1 = client.post("/api/extract-document", data={"file_path": str(gst_pdf), "use_llm": "false"})
    assert r1.status_code == 200, r1.text
    j1 = r1.json()
    assert j1["engine"] == "pdfplumber"
    assert j1["fields"]["gstin"] == "36AABCV4821K1Z5"
    assert j1["fields"]["pan"] == "AABCV4821K"
    assert not j1["has_high_risk"]
    assert any(a["code"] == "gstin_pan_match" for a in j1["compliance_alerts"])

    # 2. Seed prior verified bank account -> check HIGH RISK fraud alert on different photo cheque!
    memory._store["company_data"]["bank_account_number"] = "50200048192734"
    memory._store["company_data"]["ifsc_code"] = "HDFC0000512"

    photo = _make_cheque_photo(tmp_path / "cheque_photo.png")
    with photo.open("rb") as fh:
        r2 = client.post(
            "/api/extract-document",
            files={"file": ("cheque_photo.png", fh, "image/png")},
            data={"use_llm": "false"},
        )
    assert r2.status_code == 200, r2.text
    j2 = r2.json()
    assert "rapidocr" in j2["engine"]
    assert j2["fields"].get("ifsc_code") == "HDFC0001234"
    assert j2["fields"].get("bank_account_number") == "50200077889911"
    assert j2["has_high_risk"] is True
    assert any("HIGH RISK: Bank details changed" in a["title"] for a in j2["compliance_alerts"])


def test_excel_formula_safety_duplicate_locked_fallback_and_hindsight_learning(tmp_path: Path):
    client, _ = _make_client(tmp_path)
    xlsx = tmp_path / "Vendor_Master_Test.xlsx"

    # 1. Create sample workbook with custom headers + =IF(...) and =COUNTA(...) formulas
    rc = client.post("/api/excel/create-sample", json={"path": str(xlsx)})
    assert rc.status_code == 200, rc.text
    assert xlsx.exists()

    # 2. Initial inspect (before learning)
    ri1 = client.post("/api/excel/inspect", json={"path": str(xlsx), "use_llm": False})
    assert ri1.status_code == 200, ri1.text
    ji1 = ri1.json()
    assert ji1["column_mapping"]["Tax Reg No"] == "gstin"
    assert ji1["column_mapping"]["Vendor Acct"] == "bank_account_number"
    assert ji1["total_rows"] >= 2

    # 3. Duplicate GSTIN check (VayuCloud already on row 2)
    dup = client.post("/api/excel/fill", json={
        "path": str(xlsx),
        "row": {
            "company_legal_name": "VayuCloud Technologies Pvt. Ltd.",
            "gstin": "36AABCV4821K1Z5",
            "bank_account_number": "50200048192734",
        },
        "column_mapping": ji1["column_mapping"],
        "mode": "append",
    })
    assert dup.status_code == 200
    assert dup.json()["duplicate_detected"] is True
    assert dup.json()["ok"] is False

    # 4. Append a brand new vendor row (must preserve =COUNTA & =IF formulas!)
    new_row = {
        "company_legal_name": "Charminar Logistics Pvt. Ltd.",
        "full_name": "Kiran Rao",
        "email": "billing@charminar.example",
        "phone": "+91 40 2233 4455",
        "gstin": "36AABCC9876M1Z1",
        "pan": "AABCC9876M",
        "address": "Banjara Hills, Hyderabad 500034",
        "bank_account_number": "112233445566",
        "ifsc_code": "SBIN0004321",
    }
    rf = client.post("/api/excel/fill", json={
        "path": str(xlsx),
        "row": new_row,
        "column_mapping": ji1["column_mapping"],
        "mode": "append",
    })
    assert rf.status_code == 200, rf.text
    jf = rf.json()
    assert jf["ok"] is True
    assert jf["formulas_preserved"] >= 3
    assert jf["fallback_used"] is False

    # Confirm formulas still intact inside the saved workbook!
    wb = openpyxl.load_workbook(str(xlsx), data_only=False)
    ws = wb.active
    formulas = [
        ws.cell(r, c).value
        for r in range(1, ws.max_row + 1)
        for c in range(1, ws.max_column + 1)
        if isinstance(ws.cell(r, c).value, str) and ws.cell(r, c).value.startswith("=")
    ]
    wb.close()
    assert any("COUNTA(" in f for f in formulas), f"Missing COUNTA formula: {formulas}"
    assert any("IF(" in f for f in formulas), f"Missing IF formula: {formulas}"

    # 5. Second inspect recalls learned mapping from Hindsight automatically!
    ri2 = client.post("/api/excel/inspect", json={"path": str(xlsx), "use_llm": False})
    assert ri2.status_code == 200
    ji2 = ri2.json()
    assert ji2["learned_from_hindsight"] is True
    assert any(c["source"] == "hindsight_rule" and c["header"] == "Tax Reg No" for c in ji2["columns"])

    # 6. Locked workbook fallback -> writes to <name>_filled.xlsx
    real_save = openpyxl.Workbook.save

    def fake_locked_save(self, filename):
        if Path(str(filename)) == xlsx.resolve():
            raise PermissionError("File locked by Excel")
        return real_save(self, filename)

    with patch.object(openpyxl.Workbook, "save", fake_locked_save):
        rl = client.post("/api/excel/fill", json={
            "path": str(xlsx),
            "row": {**new_row, "company_legal_name": "Golconda Tech LLP", "gstin": "36AABCG1122K1Z8"},
            "column_mapping": ji2["column_mapping"],
            "mode": "append",
        })
    assert rl.status_code == 200, rl.text
    jl = rl.json()
    assert jl["ok"] is True
    assert jl["fallback_used"] is True
    assert jl["saved_path"].endswith("Vendor_Master_Test_updated.xlsx")
    assert Path(jl["saved_path"]).exists()

    # 7. Paginated rows endpoint for Excel -> Browser bridge
    rr = client.post("/api/excel/rows", json={"path": str(xlsx), "offset": 0, "limit": 10})
    assert rr.status_code == 200, rr.text
    jr = rr.json()
    assert jr["total"] == 3
    assert jr["rows"][0]["canonical"]["gstin"] == "36AABCV4821K1Z5"
    assert jr["rows"][2]["canonical"]["company_legal_name"] == "Charminar Logistics Pvt. Ltd."


def test_create_blank_excel_and_auto_save_readback(tmp_path: Path):
    client, _ = _make_client(tmp_path)
    target = tmp_path / "Vendors.xlsx"

    rc = client.post("/api/excel/create-blank", json={"name": "Vendors.xlsx", "path": str(target)})
    assert rc.status_code == 200, rc.text
    assert target.exists()

    rf = client.post("/api/excel/fill", json={
        "path": str(target),
        "row": {
            "full_name": "Ravi Kumar",
            "phone": "9876543210",
            "email": "ravi@vayucloud.in",
            "gstin": "36ABCDE1234F1Z5",
            "city": "Hyderabad",
        },
        "mode": "append",
    })
    assert rf.status_code == 200, rf.text
    assert rf.json()["ok"] is True

    wb = openpyxl.load_workbook(str(target), data_only=True)
    ws = wb.active
    headers = [ws.cell(1, c).value for c in range(1, ws.max_column + 1)]
    row2 = {headers[c - 1]: ws.cell(2, c).value for c in range(1, ws.max_column + 1)}
    wb.close()
    assert row2["Primary Contact"] == "Ravi Kumar"
    assert row2["Email"] == "ravi@vayucloud.in"
    assert row2["GSTIN"] == "36ABCDE1234F1Z5"
    assert row2["City"] == "Hyderabad"
