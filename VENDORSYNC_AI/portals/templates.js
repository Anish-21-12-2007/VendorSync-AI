function escapeHtml(value) {
  return String(value ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

function renderField(field) {
  const fullClass = field.fullWidth ? " full-width" : "";
  const reqMark = field.required ? '<span class="required-mark" aria-hidden="true">*</span>' : "";

  if (field.kind === "radio") {
    const optionsHtml = field.options
      .map((opt) => {
        const reqAttr = opt.required ? " required" : "";
        return `<label class="radio-option" for="${escapeHtml(opt.id)}">
          <input type="radio" id="${escapeHtml(opt.id)}" name="${escapeHtml(field.name)}" value="${escapeHtml(opt.value)}"${reqAttr}>
          <span>${escapeHtml(opt.label)}</span>
        </label>`;
      })
      .join("\n");

    return `<div class="field-group${fullClass}">
      <span class="field-label">${escapeHtml(field.label)}${reqMark}</span>
      <div class="radio-group" role="radiogroup" aria-label="${escapeHtml(field.label)}">
        ${optionsHtml}
      </div>
    </div>`;
  }

  if (field.kind === "select") {
    const reqAttr = field.required ? " required" : "";
    const optionsHtml = field.options
      .map((opt) => `<option value="${escapeHtml(opt.value)}">${escapeHtml(opt.label)}</option>`)
      .join("\n");

    return `<div class="field-group${fullClass}">
      <label class="field-label" for="${escapeHtml(field.id)}">${escapeHtml(field.label)}${reqMark}</label>
      <select class="field-select" id="${escapeHtml(field.id)}" name="${escapeHtml(field.name)}"${reqAttr}>
        ${optionsHtml}
      </select>
    </div>`;
  }

  if (field.kind === "checkbox") {
    const reqAttr = field.required ? " required" : "";
    return `<div class="field-group full-width">
      <div class="checkbox-row">
        <input type="checkbox" id="${escapeHtml(field.id)}" name="${escapeHtml(field.name)}"${reqAttr}>
        <label for="${escapeHtml(field.id)}">${escapeHtml(field.label)}${reqMark}</label>
      </div>
    </div>`;
  }

  const reqAttr = field.required ? " required" : "";
  const acceptAttr = field.accept ? ` accept="${escapeHtml(field.accept)}"` : "";
  const placeholderAttr = field.placeholder ? ` placeholder="${escapeHtml(field.placeholder)}"` : "";
  const hintHtml = field.hint ? `<span class="field-hint">${escapeHtml(field.hint)}</span>` : "";

  return `<div class="field-group${fullClass}">
    <label class="field-label" for="${escapeHtml(field.id)}">${escapeHtml(field.label)}${reqMark}</label>
    <input class="field-input" type="${escapeHtml(field.type || "text")}" id="${escapeHtml(field.id)}" name="${escapeHtml(field.name)}"${acceptAttr}${placeholderAttr}${reqAttr}>
    ${hintHtml}
  </div>`;
}

export function renderPortalPage(config) {
  const fieldsHtml = config.fields.map(renderField).join("\n");
  const checklistHtml = config.checklist
    .map((item) => `<li><strong>${escapeHtml(item.title)}</strong>${escapeHtml(item.detail)}</li>`)
    .join("\n");

  const dataAttrs = [
    `data-vendor-prefix="${escapeHtml(config.vendorPrefix)}"`,
    config.strictValidation ? 'data-strict-validation="true"' : 'data-strict-validation="false"',
    config.gstinField ? `data-gstin-field="${escapeHtml(config.gstinField)}"` : "",
    config.dateField ? `data-date-field="${escapeHtml(config.dateField)}"` : "",
  ]
    .filter(Boolean)
    .join(" ");

  return `<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="UTF-8">
  <meta name="viewport" content="width=device-width, initial-scale=1.0">
  <title>${escapeHtml(config.portalName)} | Vendor Onboarding</title>
  <link rel="stylesheet" href="/assets/styles.css">
</head>
<body class="${escapeHtml(config.themeClass)}">
  <header class="topbar">
    <div class="topbar-inner">
      <div class="brand-group">
        <div class="brand-mark" aria-hidden="true">${escapeHtml(config.brandMark)}</div>
        <div>
          <h1 class="brand-title">${escapeHtml(config.portalName)}</h1>
          <p class="brand-subtitle">${escapeHtml(config.portalSubtitle)}</p>
        </div>
      </div>
      <div class="topbar-meta">
        <span class="pill-badge">${escapeHtml(config.portalCode)}</span>
        <a class="nav-link" href="/">All Portals</a>
      </div>
    </div>
  </header>

  <main class="container">
    <div class="portal-layout">
      <aside class="sidebar-card">
        <p class="sidebar-heading">Procurement Desk</p>
        <h2 class="sidebar-title">${escapeHtml(config.sidebarTitle)}</h2>
        <p class="sidebar-copy">${escapeHtml(config.sidebarCopy)}</p>
        <ul class="checklist">
          ${checklistHtml}
        </ul>
        <div class="rule-callout">
          <strong>Validation Policy:</strong> ${escapeHtml(config.policyNote)}
        </div>
      </aside>

      <section class="form-card" aria-labelledby="form-heading">
        <div class="form-header">
          <h2 id="form-heading">${escapeHtml(config.formTitle)}</h2>
          <p>${escapeHtml(config.formDescription)}</p>
        </div>

        <div id="error-banner" class="banner banner-error" role="alert" aria-live="assertive" hidden style="display: none;">
          <span class="banner-icon" aria-hidden="true">!</span>
          <div>
            <span class="banner-title">Submission Rejected</span>
            <span class="banner-detail">Please review the highlighted requirements and try again.</span>
          </div>
        </div>

        <div id="success-banner" class="banner banner-success" role="status" aria-live="polite" hidden style="display: none;">
          <span class="banner-icon" aria-hidden="true">&#10003;</span>
          <div>
            <span class="banner-title">${escapeHtml(config.successTitle)}</span>
            <span class="banner-detail">${escapeHtml(config.successDetail)}</span>
            <span class="vendor-id-code">VND-${escapeHtml(config.vendorPrefix)}-000000</span>
          </div>
        </div>

        <form id="vendor-form" novalidate ${dataAttrs}>
          <div class="field-grid">
            ${fieldsHtml}
          </div>

          <div class="form-actions">
            <span class="submit-note">All fields marked * are mandatory for vendor activation.</span>
            <button type="submit" class="btn-primary">${escapeHtml(config.submitLabel)}</button>
          </div>
        </form>
      </section>
    </div>
  </main>

  <script src="/assets/portal-validation.js"></script>
</body>
</html>
`;
}

export function renderIndexPage() {
  return `<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="UTF-8">
  <meta name="viewport" content="width=device-width, initial-scale=1.0">
  <title>VendorSync AI | Enterprise Procurement Portals</title>
  <link rel="stylesheet" href="/assets/styles.css">
</head>
<body class="theme-apex">
  <header class="topbar">
    <div class="topbar-inner">
      <div class="brand-group">
        <div class="brand-mark" aria-hidden="true">VS</div>
        <div>
          <h1 class="brand-title">VendorSync AI — Supplier Portal Sandbox</h1>
          <p class="brand-subtitle">Three distinct enterprise procurement portals</p>
        </div>
      </div>
      <div class="topbar-meta">
        <span class="pill-badge">Local demo</span>
        <a class="nav-link" href="/health">Health JSON</a>
      </div>
    </div>
  </header>

  <main class="container">
    <div class="index-hero">
      <h2>Simulated Enterprise Procurement Portals</h2>
      <p>Each portal uses distinct visual branding, field labels, DOM identifiers, and validation rules.</p>
    </div>

    <div class="portal-grid">
      <article class="index-card">
        <div>
          <span class="index-card-tag tag-apex">Portal 1 · Slate / Blue</span>
          <h3>Apex Corp Supplier Portal</h3>
          <p>13-field enterprise onboarding form with radio account type, Net payment terms, ISO-27001 certification, PDF compliance upload, and supplier agreement checkbox.</p>
        </div>
        <a class="index-card-link" href="/portal-1">Open /portal-1</a>
      </article>

      <article class="index-card">
        <div>
          <span class="index-card-tag tag-novatech">Portal 2 · Emerald / Charcoal</span>
          <h3>NovaTech Procurement Hub</h3>
          <p>Differently worded procurement labels with strict uppercase 15-char GSTIN (no spaces) and strict DD/MM/YYYY Incorporation Date validation.</p>
        </div>
        <a class="index-card-link" href="/portal-2">Open /portal-2</a>
      </article>

      <article class="index-card">
        <div>
          <span class="index-card-tag tag-vertex">Portal 3 · Indigo / Amber</span>
          <h3>Vertex Global Vendor Gate</h3>
          <p>Third enterprise schema combining MSME/Udyam, ISO Security Cert ID, Bank Routing (IFSC), and strict GSTIN + DD/MM/YYYY validation rules.</p>
        </div>
        <a class="index-card-link" href="/portal-3">Open /portal-3</a>
      </article>
    </div>
  </main>
</body>
</html>
`;
}

export const PORTAL_CONFIGS = {
  "/portal-1": {
    portalName: "Apex Corp Supplier Portal",
    portalSubtitle: "Enterprise Vendor Onboarding & Compliance Desk",
    portalCode: "APEX-SUP-01",
    brandMark: "AC",
    themeClass: "theme-apex",
    vendorPrefix: "APEX",
    strictValidation: false,
    sidebarTitle: "Apex Onboarding Checklist",
    sidebarCopy: "Complete your corporate tax, banking, and security compliance profile for ERP supplier activation.",
    policyNote: "All mandatory fields, payment terms, compliance PDF upload, and supplier agreement must be completed prior to submission.",
    checklist: [
      { title: "Tax & Identity", detail: "Legal entity name, GSTIN, PAN, and authorized signatory." },
      { title: "Settlement Banking", detail: "Current/individual account details with IFSC routing." },
      { title: "Security & Legal", detail: "ISO-27001 reference, PDF attestation, and supplier terms." },
    ],
    formTitle: "Supplier Registration Form",
    formDescription: "Provide accurate statutory, banking, and compliance records for Apex Corp procurement review.",
    submitLabel: "Submit Supplier Registration",
    successTitle: "Supplier Registration Confirmed",
    successDetail: "Apex Corp Procurement has logged your onboarding packet.",
    fields: [
      { id: "legal_name", name: "legal_name", label: "Company Legal Name", type: "text", required: true, placeholder: "e.g. VayuCloud Technologies Pvt. Ltd." },
      { id: "corporate_email", name: "corporate_email", label: "Corporate Email", type: "email", required: true, placeholder: "procurement@company.in" },
      { id: "gstin", name: "gstin", label: "GSTIN", type: "text", required: true, placeholder: "15-character GSTIN" },
      { id: "pan", name: "pan", label: "PAN Number", type: "text", required: true, placeholder: "10-character PAN" },
      { id: "authorized_signatory_name", name: "authorized_signatory_name", label: "Authorized Signatory Name", type: "text", required: true },
      { id: "annual_turnover", name: "annual_turnover", label: "Annual Turnover (INR)", type: "text", required: true, placeholder: "e.g. 486000000" },
      { id: "bank_account_number", name: "bank_account_number", label: "Bank Account Number", type: "text", required: true },
      { id: "ifsc_code", name: "ifsc_code", label: "IFSC Code", type: "text", required: true, placeholder: "e.g. HDFC0000512" },
      {
        kind: "radio",
        name: "account_type",
        label: "Account Type",
        required: true,
        options: [
          { id: "account_type_company", value: "company", label: "Company", required: true },
          { id: "account_type_individual", value: "individual", label: "Individual", required: false },
        ],
      },
      {
        kind: "select",
        id: "payment_terms",
        name: "payment_terms",
        label: "Payment Terms",
        required: true,
        options: [
          { value: "", label: "Select..." },
          { value: "net15", label: "Net 15" },
          { value: "net30", label: "Net 30" },
          { value: "net45", label: "Net 45" },
          { value: "net60", label: "Net 60" },
        ],
      },
      { id: "iso_27001_cert_id", name: "iso_27001_cert_id", label: "ISO-27001 Certificate Number", type: "text", required: true },
      { id: "compliance_pdf", name: "compliance_pdf", label: "Compliance PDF", type: "file", accept: ".pdf", required: true, hint: "Accepted format: .pdf" },
      { kind: "checkbox", id: "supplier_agreement", name: "supplier_agreement", label: "Supplier Agreement — I certify that all furnished supplier details are accurate.", required: true },
    ],
  },

  "/portal-2": {
    portalName: "NovaTech Procurement Hub",
    portalSubtitle: "Strategic Partner Qualification & Tax Verification",
    portalCode: "NOVA-HUB-02",
    brandMark: "NT",
    themeClass: "theme-novatech",
    vendorPrefix: "NOVA",
    strictValidation: true,
    gstinField: "gst_number",
    dateField: "incorporation_date",
    sidebarTitle: "NovaTech Gatekeeping",
    sidebarCopy: "Automated pre-screening validates statutory tax formatting and entity incorporation records.",
    policyNote: "GSTIN must be 15 uppercase alphanumeric characters with no spaces. Incorporation Date must strictly follow DD/MM/YYYY.",
    checklist: [
      { title: "Strict GSTIN Format", detail: "15 uppercase alphanumeric chars with zero whitespace." },
      { title: "Statutory Identifiers", detail: "PAN, MSME/Udyam registration, and incorporation date." },
      { title: "Treasury & Revenue", detail: "Settlement IFSC and FY25 annual revenue declaration." },
    ],
    formTitle: "Partner Qualification Intake",
    formDescription: "Submit entity tax, MSME registration, and treasury routing information to NovaTech.",
    submitLabel: "Validate & Submit Partner Profile",
    successTitle: "NovaTech Partner Approved",
    successDetail: "Your partner qualification packet passed automated statutory validation.",
    fields: [
      { id: "entity_name", name: "entity_name", label: "Registered Entity Name", type: "text", required: true },
      { id: "gst_number", name: "gst_number", label: "Primary Tax ID (GST)", type: "text", required: true, hint: "15 uppercase alphanumeric chars, no spaces" },
      { id: "pan_number", name: "pan_number", label: "Permanent Account Number", type: "text", required: true },
      { id: "director_name", name: "director_name", label: "Primary Director / Signatory", type: "text", required: true },
      { id: "bank_ifsc", name: "bank_ifsc", label: "Settlement IFSC", type: "text", required: true },
      { id: "annual_revenue", name: "annual_revenue", label: "FY25 Revenue", type: "text", required: true },
      { id: "incorporation_date", name: "incorporation_date", label: "Incorporation Date", type: "text", required: true, placeholder: "DD/MM/YYYY", hint: "Strict DD/MM/YYYY format" },
      { id: "udyam_number", name: "udyam_number", label: "MSME / Udyam Registration Number", type: "text", required: true },
    ],
  },

  "/portal-3": {
    portalName: "Vertex Global Vendor Gate",
    portalSubtitle: "Cross-Enterprise Supplier Risk & Registry Portal",
    portalCode: "VTX-GATE-03",
    brandMark: "VG",
    themeClass: "theme-vertex",
    vendorPrefix: "VTX",
    strictValidation: true,
    gstinField: "gstin_number",
    dateField: "date_of_incorporation",
    sidebarTitle: "Vertex Compliance Gate",
    sidebarCopy: "Fast-track vendor onboarding for pre-qualified cloud, security, and managed service providers.",
    policyNote: "Strict schema checks enforce 15-char uppercase GSTIN without spaces and DD/MM/YYYY incorporation dates.",
    checklist: [
      { title: "Organization & Registry", detail: "Vendor organization, GST registration, and Udyam code." },
      { title: "Security & Signatory", detail: "ISO Security Cert ID and designated Signatory Officer." },
      { title: "Contact & Banking", detail: "Primary contact email and Bank Routing (IFSC)." },
    ],
    formTitle: "Global Vendor Gate Application",
    formDescription: "Complete all mandatory vendor gate controls for automated compliance clearance.",
    submitLabel: "Complete Vendor Onboarding",
    successTitle: "Vertex Vendor Gate Cleared",
    successDetail: "Vendor organization has been registered in the Vertex Global supplier directory.",
    fields: [
      { id: "organization_name", name: "organization_name", label: "Vendor Organization", type: "text", required: true },
      { id: "gstin_number", name: "gstin_number", label: "Indian GST Registration", type: "text", required: true, hint: "15 uppercase alphanumeric chars, no spaces" },
      { id: "msme_id", name: "msme_id", label: "Udyam / MSME Code", type: "text", required: true },
      { id: "authorized_signatory", name: "authorized_signatory", label: "Signatory Officer", type: "text", required: true },
      { id: "bank_ifsc", name: "bank_ifsc", label: "Bank Routing (IFSC)", type: "text", required: true },
      { id: "iso_cert_id", name: "iso_cert_id", label: "ISO Security Cert ID", type: "text", required: true },
      { id: "contact_email", name: "contact_email", label: "Primary Contact Email", type: "email", required: true },
      { id: "date_of_incorporation", name: "date_of_incorporation", label: "Incorporation Date", type: "text", required: true, placeholder: "DD/MM/YYYY", hint: "Strict DD/MM/YYYY format" },
    ],
  },
};
