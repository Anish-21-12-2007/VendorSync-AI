(function () {
  const GSTIN_REGEX = /^[A-Z0-9]{15}$/;
  const DATE_REGEX = /^(0[1-9]|[12]\d|3[01])\/(0[1-9]|1[0-2])\/\d{4}$/;

  let submitCounter = 0;

  function showError(errorBanner, successBanner, message) {
    submitCounter += 1;
    successBanner.hidden = true;
    successBanner.style.display = "none";

    const detail = errorBanner.querySelector(".banner-detail");
    if (detail) {
      detail.textContent = message;
    } else {
      errorBanner.textContent = message;
    }
    errorBanner.setAttribute("data-attempt", String(submitCounter));
    errorBanner.hidden = false;
    errorBanner.style.display = "flex";
    errorBanner.classList.remove("is-active");
    void errorBanner.offsetWidth;
    errorBanner.classList.add("is-active");
  }

  function showSuccess(errorBanner, successBanner, prefix) {
    submitCounter += 1;
    errorBanner.hidden = true;
    errorBanner.style.display = "none";
    errorBanner.classList.remove("is-active");

    const vendorCode = `VND-${prefix}-${String(100000 + (Date.now() % 900000))}`;
    const codeEl = successBanner.querySelector(".vendor-id-code");
    if (codeEl) {
      codeEl.textContent = vendorCode;
    }
    successBanner.setAttribute("data-attempt", String(submitCounter));
    successBanner.hidden = false;
    successBanner.style.display = "flex";
  }

  function getLabelText(form, el) {
    if (el.id) {
      const label = form.querySelector(`label[for="${CSS.escape(el.id)}"]`);
      if (label) {
        return label.textContent.replace(/\*/g, "").trim();
      }
    }
    return el.getAttribute("aria-label") || el.name || el.id || "Required field";
  }

  function validateRequiredControls(form) {
    const controls = Array.from(form.querySelectorAll("input, select, textarea"));
    const checkedRadioGroups = new Set();

    for (const el of controls) {
      if (el.disabled || el.type === "hidden" || el.type === "submit" || el.type === "button") {
        continue;
      }
      if (el.type === "radio") {
        const groupName = el.name;
        if (!groupName || checkedRadioGroups.has(groupName)) {
          continue;
        }
        const group = Array.from(form.querySelectorAll(`input[type="radio"][name="${CSS.escape(groupName)}"]`));
        const isGroupRequired = group.some((item) => item.required);
        checkedRadioGroups.add(groupName);
        if (isGroupRequired && !group.some((item) => item.checked)) {
          return "Account Type is required. Please select Company or Individual.";
        }
        continue;
      }
      if (!el.required) {
        continue;
      }
      if (el.type === "checkbox") {
        if (!el.checked) {
          return `${getLabelText(form, el)} must be checked before submitting.`;
        }
      } else if (el.type === "file") {
        if (!el.files || el.files.length === 0) {
          return `${getLabelText(form, el)} is required. Please attach a PDF document.`;
        }
      } else {
        if (!String(el.value || "").trim()) {
          return `${getLabelText(form, el)} is required and cannot be empty.`;
        }
      }
    }
    return null;
  }

  function initPortalValidation() {
    const form = document.getElementById("vendor-form");
    const errorBanner = document.getElementById("error-banner");
    const successBanner = document.getElementById("success-banner");
    if (!form || !errorBanner || !successBanner) {
      return;
    }

    const strictMode = form.dataset.strictValidation === "true";
    const gstinFieldId = form.dataset.gstinField || "";
    const dateFieldId = form.dataset.dateField || "";
    const vendorPrefix = form.dataset.vendorPrefix || "PORTAL";

    form.addEventListener("submit", function (event) {
      event.preventDefault();

      const missingError = validateRequiredControls(form);
      if (missingError) {
        showError(errorBanner, successBanner, missingError);
        return;
      }

      if (strictMode) {
        if (gstinFieldId) {
          const gstinEl = document.getElementById(gstinFieldId);
          const gstinVal = gstinEl ? String(gstinEl.value || "") : "";
          if (!GSTIN_REGEX.test(gstinVal)) {
            showError(
              errorBanner,
              successBanner,
              "Validation Error: GSTIN must be 15 uppercase alphanumeric chars with no spaces (e.g., 36AABCV4821K1Z5)."
            );
            return;
          }
        }

        if (dateFieldId) {
          const dateEl = document.getElementById(dateFieldId);
          const dateVal = dateEl ? String(dateEl.value || "").trim() : "";
          if (!DATE_REGEX.test(dateVal)) {
            showError(
              errorBanner,
              successBanner,
              "Validation Error: Incorporation Date must be formatted strictly as DD/MM/YYYY (e.g., 14/08/2019)."
            );
            return;
          }
        }
      }

      showSuccess(errorBanner, successBanner, vendorPrefix);
    });
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", initPortalValidation);
  } else {
    initPortalValidation();
  }
})();
