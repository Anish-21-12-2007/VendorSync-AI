"""Create clearly marked synthetic fixtures without overwriting supplier documents."""
import json
from pathlib import Path
from fpdf import FPDF

DATA = Path(__file__).resolve().parent / "data"


def generate():
    samples = DATA / "samples"
    samples.mkdir(exist_ok=True)
    pdfs = DATA / "pdfs"
    pdfs.mkdir(exist_ok=True)
    for name, city, state, pan, tax, contact, account in [
        ("Juniper Fabrication", "Pune", "Maharashtra", "AAACJ2345K", "27", "Dev Rao", "900001234001"),
        ("Kaveri Instruments", "Bengaluru", "Karnataka", "AAACK5678M", "29", "Leela Shah", "900001234002"),
    ]:
        target = samples / (name.replace(" ", "_") + ".json")
        if target.exists():
            continue
        facts = {
            "legal_name": name + " Private Limited", "authorized_signatory_name": contact,
            "corporate_email": "purchasing@" + name.lower().replace(" ", "") + ".example",
            "phone": "+91 90000 12345", "registered_address": "21 Sample Industrial Estate, " + city + ", " + state,
            "city": city, "state": state, "country": "India", "bank_account_number": account,
            "ifsc_code": "DEMO0001234", "pan": pan, "gstin": tax + pan + "1Z5",
            "po_number": "PO-2026-1042", "payment_terms": "net30",
        }
        target.write_text(json.dumps(facts, indent=2) + "\n", encoding="utf8")
    for slug, title, fact in [
        ("GST_Registration", "GST registration", "Registration status: Sample supplier"),
        ("Cancelled_Cheque", "Bank verification", "Bank name: Demo Bank"),
        ("ISO_27001", "ISO 27001 compliance", "Scope: Cloud operations"),
        ("PAN", "Tax identification", "Entity type: Private limited company"),
        ("SOC2", "SOC 2 assurance", "Scope: Information security"),
    ]:
        target = pdfs / ("demo-only-" + slug + ".pdf")
        if target.exists():
            continue
        pdf = FPDF()
        pdf.add_page()
        pdf.set_fill_color(20, 42, 62)
        pdf.rect(0, 0, 210, 42, "F")
        pdf.set_text_color(255, 255, 255)
        pdf.set_font("Helvetica", "B", 18)
        pdf.text(18, 25, "VendorSync AI   /   Supplier test file")
        pdf.set_text_color(20, 42, 62)
        pdf.text(18, 64, title)
        pdf.set_font("Helvetica", size=12)
        pdf.text(18, 80, fact)
        pdf.text(18, 91, "Reference: DEMO-" + slug)
        pdf.set_text_color(175, 55, 30)
        pdf.text(18, 122, "SYNTHETIC TEST DATA  /  NO LEGAL OR FINANCIAL VALIDITY")
        pdf.output(str(target))


if __name__ == "__main__":
    generate()
