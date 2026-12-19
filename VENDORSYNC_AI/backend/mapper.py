"""Semantic field mapper and portal rejection diagnostic engine for VendorSync AI."""

from __future__ import annotations

import json
import re
from typing import Any

from llm_adapter import ChatGptLoginAdapter
from models import FormField, MemoryReference

# Maps canonical company_data keys to common portal field identifiers / labels.
CANONICAL_ALIASES: dict[str, tuple[str, ...]] = {
    "legal_name": (
        "legal_name",
        "vendor_name",
        "vendor_legal_name",
        "company_name",
        "supplier_name",
        "organization_name",
        "entity_name",
        "registered_name",
        "business_name",
        "registered_business_name",
        "company legal name",
        "vendor legal name",
        "legal entity name",
        "supplier legal name",
    ),
    "trade_name": ("trade_name", "brand_name", "dba", "doing_business_as"),
    "entity_type": ("entity_type", "constitution", "company_type", "business_type", "organization_type"),
    "account_type": ("account_type", "vendor_type", "supplier_type", "registration_type"),
    "cin": ("cin", "cin_number", "corporate_identity_number", "corporate_id", "roc_number"),
    "gstin": ("gstin", "gst_number", "gst_no", "gstin_number", "gst_id", "gst", "tax_gstin"),
    "pan": ("pan", "pan_number", "pan_no", "permanent_account_number", "tax_pan"),
    "msme_udyam_id": (
        "msme_udyam_id",
        "udyam_id",
        "udyam_number",
        "msme_id",
        "msme_number",
        "udyam_registration",
        "msme",
        "udyam",
    ),
    "incorporation_date": (
        "incorporation_date",
        "date_of_incorporation",
        "incorp_date",
        "established_date",
        "founded_date",
        "registration_date",
    ),
    "corporate_email": (
        "corporate_email",
        "contact_email",
        "email",
        "official_email",
        "official_email_address",
        "procurement_email",
        "vendor_email",
        "accounts_email",
        "business_email",
    ),
    "phone": ("phone", "contact_phone", "phone_number", "mobile", "telephone", "tel", "contact_number"),
    "website": ("website", "company_website", "supplier_website", "url", "web_url", "homepage"),
    "registered_address": (
        "registered_address",
        "address",
        "street_address",
        "office_address",
        "billing_address",
        "company_address",
    ),
    "city": ("city", "town"),
    "state": ("state", "province"),
    "pin_code": ("pin_code", "pincode", "postal_code", "zip", "zip_code"),
    "country": ("country", "nation"),
    "authorized_signatory_name": (
        "authorized_signatory_name",
        "signatory_name",
        "authorized_signatory",
        "director_name",
        "contact_person",
        "rep_name",
    ),
    "authorized_signatory_designation": (
        "authorized_signatory_designation",
        "signatory_designation",
        "designation",
        "role",
    ),
    "authorized_signatory_din": ("authorized_signatory_din", "din", "din_number", "director_din"),
    "bank_name": ("bank_name", "beneficiary_bank"),
    "bank_branch": ("bank_branch", "branch_name", "branch"),
    "bank_account_number": (
        "bank_account_number",
        "account_number",
        "bank_account",
        "acct_no",
        "beneficiary_account",
    ),
    "ifsc_code": ("ifsc_code", "ifsc", "bank_ifsc"),
    "fy25_turnover_inr": ("fy25_turnover_inr", "fy25_turnover", "annual_turnover", "turnover", "annual_revenue"),
    "iso_27001_cert_id": (
        "iso_27001_cert_id",
        "iso_27001",
        "iso_cert_id",
        "iso_certificate_number",
        "iso27001",
        "iso_id",
    ),
    "soc2_status": ("soc2_status", "soc2", "soc_2_status", "soc2_compliance"),
    "payment_terms": ("payment_terms", "terms", "credit_terms"),
    "sac_code": ("sac_code", "hsn_sac", "sac"),
    "supplier_agreement": (
        "supplier_agreement",
        "terms_accepted",
        "agree_terms",
        "declaration",
        "nda_accepted",
        "agreement",
    ),
}

ALIAS_TO_CANONICAL: dict[str, str] = {}
for _canon, _aliases in CANONICAL_ALIASES.items():
    for _alias in _aliases:
        ALIAS_TO_CANONICAL[_alias.casefold()] = _canon

OPTIONAL_TEXT_KEYS = {"notes", "comments", "remarks", "additional_notes", "description", "memo"}


def _norm(text: str) -> str:
    return re.sub(r"[^a-z0-9]+", "_", text.strip().casefold()).strip("_")


def resolve_canonical_key(
    *,
    field_id: str | None = None,
    field_name: str | None = None,
    field_label: str | None = None,
) -> str:
    """Resolve a scraped DOM field identifier/label to a canonical company_data key."""
    candidates = [c for c in (field_id, field_name, field_label) if c]
    for raw in candidates:
        low = raw.strip().casefold()
        normed = _norm(raw)
        if low in ALIAS_TO_CANONICAL:
            return ALIAS_TO_CANONICAL[low]
        if normed in ALIAS_TO_CANONICAL:
            return ALIAS_TO_CANONICAL[normed]

    # Substring matching for compound labels like "Company GSTIN (15 chars)"
    joined = " ".join(candidates).casefold()
    for canon, aliases in CANONICAL_ALIASES.items():
        for alias in sorted(aliases, key=len, reverse=True):
            if len(alias) >= 3 and re.search(rf"\b{re.escape(alias)}\b", joined):
                return canon

    best = field_name or field_id or field_label or "unknown_field"
    return _norm(best) or "unknown_field"


def preferred_field_key(field: FormField) -> str:
    """Return the identifier key that automation/agent_runner.py matches cleanly."""
    return field.name or field.id or field.selector or field.label


def _group_fields(fields: list[FormField]) -> list[FormField]:
    """Collapse radio button options sharing the same `name` into one logical form field."""
    grouped: list[FormField] = []
    seen_radio_names: set[str] = set()
    for field in fields:
        if field.type.lower() == "radio" and field.name:
            key = field.name.casefold()
            if key in seen_radio_names:
                # Preserve required=True if any option in the group is required
                for existing in grouped:
                    if existing.type.lower() == "radio" and existing.name.casefold() == key:
                        if field.required:
                            existing.required = True
                continue
            seen_radio_names.add(key)
        grouped.append(field.model_copy())
    return grouped


def _coerce_value_for_field(field: FormField, value: Any) -> Any:
    ftype = field.type.lower()
    if ftype == "checkbox":
        if isinstance(value, bool):
            return value
        return str(value).strip().casefold() in {"1", "true", "yes", "on", "checked", "agree"}
    return value


def _apply_recalled_rules(
    *,
    canonical_key: str,
    value: Any,
    recalled_rules: list[str],
    date_format: str = "DD/MM/YYYY",
) -> Any:
    """Apply learned Portal Rejection & Rule Memory constraints before submitting."""
    if not isinstance(value, str):
        return value
    rules_blob = " | ".join(recalled_rules).casefold()
    updated = value

    if canonical_key == "gstin" and ("gstin" in rules_blob or "no spaces" in rules_blob or "15 uppercase" in rules_blob):
        updated = re.sub(r"\s+", "", updated).upper()
    elif canonical_key == "pan" and ("pan" in rules_blob or "uppercase" in rules_blob):
        updated = re.sub(r"\s+", "", updated).upper()
    elif canonical_key == "ifsc_code" and ("ifsc" in rules_blob or "hyphens" in rules_blob or "11 uppercase" in rules_blob):
        updated = re.sub(r"[\s-]+", "", updated).upper()
    elif canonical_key == "authorized_signatory_din" and ("din" in rules_blob or "8" in rules_blob):
        digits = re.sub(r"\D+", "", updated)
        if digits:
            updated = digits.zfill(8)
    elif canonical_key == "msme_udyam_id" and ("udyam" in rules_blob or "msme" in rules_blob):
        updated = updated.strip().upper()
    elif canonical_key == "incorporation_date" and ("dd/mm/yyyy" in rules_blob or date_format == "DD/MM/YYYY"):
        updated = _normalize_date_ddmmyyyy(updated)

    return updated


def _normalize_date_ddmmyyyy(raw: str) -> str:
    text = raw.strip()
    iso_match = re.fullmatch(r"(\d{4})[-/](\d{1,2})[-/](\d{1,2})", text)
    if iso_match:
        yyyy, mm, dd = iso_match.groups()
        return f"{int(dd):02d}/{int(mm):02d}/{yyyy}"
    dash_dmy = re.fullmatch(r"(\d{1,2})-(\d{1,2})-(\d{4})", text)
    if dash_dmy:
        dd, mm, yyyy = dash_dmy.groups()
        return f"{int(dd):02d}/{int(mm):02d}/{yyyy}"
    return text


def _is_optional_unmapped(field: FormField, canonical_key: str) -> bool:
    if field.type.lower() == "file":
        return True  # agent_runner.py auto-uploads supplier PDFs for all file inputs
    if field.required:
        return False
    if canonical_key in OPTIONAL_TEXT_KEYS or field.type.lower() == "textarea":
        return True
    if not field.required and canonical_key == "website":
        return True
    return False


async def map_portal_fields(
    *,
    portal_name: str,
    fields: list[FormField],
    company_facts: dict[str, Any],
    workflow_prefs: dict[str, Any],
    recalled_memories: list[MemoryReference],
    reflection_summary: str,
    llm: ChatGptLoginAdapter,
) -> tuple[dict[str, Any], list[dict[str, Any]], list[str], str]:
    """Map portal fields using Hindsight memories + ChatGPT login adapter (or rule fallback)."""
    logical_fields = _group_fields(fields)
    recalled_rules = [m.content for m in recalled_memories if m.layer == "portal_rule"]
    date_format = str(workflow_prefs.get("date_format") or "DD/MM/YYYY")

    # Deterministic mapping from Hindsight Company Data + Workflow Prefs + Portal Rules
    mapped_values: dict[str, Any] = {}
    missing_fields: list[dict[str, Any]] = []
    unmatched_fields: list[FormField] = []

    for field in logical_fields:
        if field.type.lower() == "file":
            continue
        canon = resolve_canonical_key(field_id=field.id, field_name=field.name, field_label=field.label)
        if canon in company_facts and company_facts[canon] not in (None, ""):
            val = _coerce_value_for_field(field, company_facts[canon])
            val = _apply_recalled_rules(
                canonical_key=canon,
                value=val,
                recalled_rules=recalled_rules,
                date_format=date_format,
            )
            mapped_values[preferred_field_key(field)] = val
        else:
            unmatched_fields.append(field)

    llm_mode = "local_rule_fallback"
    if llm.is_session_active and unmatched_fields:
        instructions = (
            "You are VendorSync AI's schema mapping agent. Given HTML form fields, recalled Hindsight "
            "Company Data, Workflow Preferences, and Portal Rejection Rules, return ONLY a JSON object with keys: "
            '{"mapped_values": {<field_key>: <value>}, "missing_field_keys": [<field_key>]}. '
            "Never invent corporate data that is not in the provided facts. Always apply all portal formatting rules."
        )
        prompt = json.dumps(
            {
                "portal_name": portal_name,
                "fields": [f.model_dump() for f in unmatched_fields if f.type.lower() != "file"],
                "company_facts": company_facts,
                "workflow_preferences": workflow_prefs,
                "portal_rules": recalled_rules,
                "reflection_summary": reflection_summary,
            },
            indent=2,
        )
        llm_json, llm_mode = await llm.complete_json(instructions=instructions, prompt=prompt)
        if llm_json and isinstance(llm_json.get("mapped_values"), dict):
            valid_keys = {preferred_field_key(f): f for f in unmatched_fields if f.type.lower() != "file"}
            for key, val in llm_json["mapped_values"].items():
                if key in valid_keys and val not in (None, ""):
                    field = valid_keys[key]
                    canon = resolve_canonical_key(field_id=field.id, field_name=field.name, field_label=field.label)
                    coerced = _coerce_value_for_field(field, val)
                    mapped_values[key] = _apply_recalled_rules(
                        canonical_key=canon,
                        value=coerced,
                        recalled_rules=recalled_rules,
                        date_format=date_format,
                    )

    for field in logical_fields:
        if field.type.lower() == "file":
            continue
        fkey = preferred_field_key(field)
        if fkey in mapped_values:
            continue
        canon = resolve_canonical_key(field_id=field.id, field_name=field.name, field_label=field.label)
        if _is_optional_unmapped(field, canon):
            continue
        missing_fields.append(
            {
                "id": field.id,
                "name": field.name,
                "label": field.label or field.name or field.id,
                "type": field.type,
                "selector": field.selector,
                "canonical_key": canon,
            }
        )

    return mapped_values, missing_fields, recalled_rules, llm_mode


async def diagnose_rejection(
    *,
    portal_name: str,
    error_message: str,
    failed_payload: dict[str, Any],
    company_facts: dict[str, Any],
    llm: ChatGptLoginAdapter,
) -> tuple[str, dict[str, Any], str | None, str | None]:
    """Diagnose a portal rejection, returning `(learned_rule, corrected_payload, target_field, canonical_key)`."""
    err_low = error_message.casefold()

    # Deterministic, domain-accurate validation diagnostics
    def _find_payload_key(*hints: str) -> str | None:
        for k in failed_payload:
            kl = k.casefold()
            if any(h in kl for h in hints):
                return k
        return None

    # 1. GSTIN validation
    if "gstin" in err_low or "gst" in err_low:
        key = _find_payload_key("gstin", "gst") or "gstin"
        raw = str(failed_payload.get(key) or company_facts.get("gstin") or "")
        fixed = re.sub(r"\s+", "", raw).upper()
        rule = "GSTIN must be 15 uppercase alphanumeric chars with no spaces"
        return rule, {key: fixed}, key, "gstin"

    # 2. IFSC validation
    if "ifsc" in err_low:
        key = _find_payload_key("ifsc") or "ifsc_code"
        raw = str(failed_payload.get(key) or company_facts.get("ifsc_code") or "")
        fixed = re.sub(r"[\s-]+", "", raw).upper()
        rule = "IFSC code must be 11 uppercase alphanumeric chars with no spaces or hyphens"
        return rule, {key: fixed}, key, "ifsc_code"

    # 3. PAN validation
    if "pan" in err_low:
        key = _find_payload_key("pan") or "pan"
        raw = str(failed_payload.get(key) or company_facts.get("pan") or "")
        fixed = re.sub(r"\s+", "", raw).upper()
        rule = "PAN must be 10 uppercase alphanumeric chars with no spaces"
        return rule, {key: fixed}, key, "pan"

    # 4. DIN validation
    if "din" in err_low:
        key = _find_payload_key("din") or "authorized_signatory_din"
        raw = str(failed_payload.get(key) or company_facts.get("authorized_signatory_din") or "")
        digits = re.sub(r"\D+", "", raw).zfill(8)
        rule = "DIN must be exactly 8 zero-padded numeric digits with no spaces"
        return rule, {key: digits}, key, "authorized_signatory_din"

    # 5. Incorporation Date / DD/MM/YYYY
    if "dd/mm/yyyy" in err_low or "date" in err_low or "incorporation" in err_low:
        key = _find_payload_key("incorporation", "date") or "incorporation_date"
        raw = str(failed_payload.get(key) or company_facts.get("incorporation_date") or "")
        fixed = _normalize_date_ddmmyyyy(raw)
        rule = "Incorporation date must be formatted strictly as DD/MM/YYYY"
        return rule, {key: fixed}, key, "incorporation_date"

    # 6. Udyam / MSME
    if "udyam" in err_low or "msme" in err_low:
        key = _find_payload_key("udyam", "msme") or "msme_udyam_id"
        raw = str(failed_payload.get(key) or company_facts.get("msme_udyam_id") or "")
        fixed = raw.strip().upper()
        rule = "MSME Udyam ID must be uppercase with hyphens (UDYAM-XX-00-0000000)"
        return rule, {key: fixed}, key, "msme_udyam_id"

    # 7. Account type / Payment terms / Supplier agreement
    if "account type" in err_low or "account_type" in err_low:
        key = _find_payload_key("account_type") or "account_type"
        return "Account type must be Company", {key: "company"}, key, "account_type"

    if "payment terms" in err_low or "agreement" in err_low:
        correction: dict[str, Any] = {}
        terms_key = _find_payload_key("payment_terms", "terms")
        agree_key = _find_payload_key("agreement", "declaration")
        if terms_key:
            correction[terms_key] = str(company_facts.get("payment_terms") or "net30")
        if agree_key:
            correction[agree_key] = True
        if not correction:
            correction = {"payment_terms": "net30", "supplier_agreement": True}
        return (
            "Payment terms must be selected (net30) and supplier agreement must be checked",
            correction,
            terms_key or agree_key,
            "payment_terms",
        )

    if llm.is_session_active:
        instructions = (
            "You diagnose B2B vendor portal form validation errors. Return ONLY a valid JSON object: "
            '{"learned_rule": "<generalizable rule>", "target_field": "<field_key_from_failed_payload>", '
            '"corrected_value": <corrected value>}.'
        )
        prompt = json.dumps(
            {
                "portal_name": portal_name,
                "error_message": error_message,
                "failed_payload": failed_payload,
                "company_facts": company_facts,
            },
            indent=2,
        )
        llm_json, _ = await llm.complete_json(instructions=instructions, prompt=prompt)
        if llm_json and llm_json.get("learned_rule") and llm_json.get("target_field"):
            tf = str(llm_json["target_field"])
            if tf in failed_payload and "corrected_value" in llm_json:
                canon = resolve_canonical_key(field_name=tf)
                return str(llm_json["learned_rule"]), {tf: llm_json["corrected_value"]}, tf, canon

    # 8. Generic space/uppercase cleanup on any suspicious string field
    for k, v in failed_payload.items():
        if isinstance(v, str) and (" " in v.strip() or v != v.upper()) and ("space" in err_low or "uppercase" in err_low):
            fixed = re.sub(r"\s+", "", v).upper()
            canon = resolve_canonical_key(field_name=k)
            return f"Field '{k}' must be uppercase with no spaces", {k: fixed}, k, canon

    # Safe fallback: return normalized first string field if nothing else matched
    first_key = next(iter(failed_payload), None)
    if first_key:
        val = str(failed_payload[first_key]).strip()
        return f"Normalize '{first_key}' per portal error: {error_message}", {first_key: val}, first_key, None
    return f"Portal validation rule: {error_message}", {}, None, None
