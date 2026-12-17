export const scenarios = {
  kyc: {
    title: "Supplier onboarding",
    subtitle: "Verify the supplier’s identity, tax registration and bank details.",
    fields: [
      ["legal_name","Company legal name","text","Registered business name"],
      ["authorized_signatory_name","Primary contact","text","Full name"],
      ["corporate_email","Business email","email","name@company.com"],
      ["phone","Contact phone","tel","+91 40 1234 5678"],
      ["gst_number","GSTIN / Tax ID","text","15 uppercase characters"],
      ["pan","PAN / EIN","text","ABCDE1234F or 12-3456789"],
      ["registered_address","Registered address","text","Street, city and postal code"],
      ["bank_account_number","Bank account number","text","9 to 18 digits"],
      ["ifsc_code","Bank IFSC","text","ABCD0123456"],
      ["gst_certificate","GST certificate","file","PDF up to 10 MiB"],
      ["bank_letter","Bank letter or cancelled cheque","file","PDF up to 10 MiB"]
    ]
  },
  procurement: {
    title: "Procurement validation",
    subtitle: "Check tax formatting, purchase order terms and compliance evidence.",
    fields: [
      ["legal_name","Company legal name","text","Registered business name"],
      ["po_number","Purchase order number","text","PO-2026-1042"],
      ["corporate_email","Accounts email","email","billing@company.com"],
      ["phone","Contact phone","tel","+91 40 1234 5678"],
      ["gst_number","GSTIN","text","15 uppercase characters"],
      ["payment_terms","Payment terms","select"],
      ["iso_certificate","ISO 27001 certificate","file","PDF up to 10 MiB"]
    ]
  }
};

export function validate(scenario, form) {
  const value = key => String(form.get(key) ?? "");
  const checks = {
    legal_name: [/\S/, "Enter the registered business name."],
    authorized_signatory_name: [/\S/, "Enter the primary contact."],
    corporate_email: [/^[^\s@]+@[^\s@]+\.[^\s@]{2,}$/, "Enter a valid business email address."],
    phone: [/^(?=(?:\D*\d){10,15}\D*$)\+?\d[\d ()-]*\d$/, "Phone must contain 10–15 digits."],
    gst_number: [/^[0-9]{2}[A-Z]{5}\d{4}[A-Z][A-Z0-9]Z[A-Z0-9]$/, "GSTIN must be 15 uppercase characters with no spaces, for example 36AABCV4821K1Z5."],
    pan: [/^(?:[A-Z]{5}\d{4}[A-Z]|\d{2}-?\d{7})$/, "PAN must be uppercase or use a nine-digit EIN."],
    bank_account_number: [/^\d{9,18}$/, "Bank account must contain 9–18 digits."],
    ifsc_code: [/^[A-Z]{4}0[A-Z0-9]{6}$/, "IFSC must contain 11 uppercase characters and a zero in position five."],
    po_number: [/^PO-\d{4}-\d{4}$/, "Use the purchase order format PO-YYYY-NNNN."],
    payment_terms: [/^net(15|30|45|60)$/, "Select payment terms."]
  };
  for (const [key,label,type] of scenarios[scenario].fields) {
    if (type === "file") {
      const file = form.get(key);
      if (!file?.size || file.size > 10*1024*1024 || !/\.pdf$/i.test(file.name))
        return label + " requires a PDF up to 10 MiB.";
    } else {
      const [pattern, message] = checks[key] ?? [/\S/, label + " is required."];
      if (!pattern.test(value(key))) return message;
    }
  }
  return "";
}

