# VendorSync AI

**Local-first Chat-First AI Workspace for Vendor Onboarding, Excel Sync, Built-in Compliance Browsing & Persistent Agent Memory**

![.NET 10 WPF](https://img.shields.io/badge/.NET_10-WPF_Desktop-512BD4?style=flat-square&logo=dotnet) ![Python FastAPI](https://img.shields.io/badge/Python_3.12-FastAPI-009688?style=flat-square&logo=fastapi) ![Ollama qwen3:8b](https://img.shields.io/badge/Ollama-qwen3%3A8b-111827?style=flat-square) ![Hindsight Memory](https://img.shields.io/badge/Hindsight-Cloud_%2B_Local_Mirror-4F46E5?style=flat-square) ![Band AI Desktop](https://img.shields.io/badge/Band_AI-Desktop_Companion-2563EB?style=flat-square) ![WebView2](https://img.shields.io/badge/WebView2-Split--Screen_Browser-0078D4?style=flat-square) ![Build](https://img.shields.io/badge/Release_Build-0_Warnings_%7C_0_Errors-16A34A?style=flat-square)

[Demo Video](#demo-video) · [Live Excel Sync](#live-excel-auto-fill--sync) · [How Hindsight & Band AI Work](#core-technology-breakdown) · [Visual Showcase](#visual-feature-showcase) · [Architecture](#architecture-overview) · [Quick Start](#quick-start) · [Verification](#verification-snapshot)

![VendorSync AI Chat-First Workspace](docs/media/01_chat_first_workspace.png)

> **Demo Video:** _Add your public YouTube walkthrough URL here once uploaded._ ([Skip to Live Excel Sync](#live-excel-auto-fill--sync))

VendorSync AI replaces scattered vendor-onboarding tabs, spreadsheets, and manual copy-pasting with a **single Chat-First Windows desktop workspace**. Connect an `.xlsx` workbook, drop PDFs or cheque photos, paste any supplier portal link, talk in Voice Mode, and let persistent agent memory handle disambiguation, learned portal rules, formula-safe Excel updates, and bank-change fraud protection — **all while keeping Submit strictly manual**.

---

## Core Technology Breakdown

Every core platform has a concrete, verified role in the production workflow:

| Platform | Role in VendorSync AI | Where It Lives |
| --- | --- | --- |
| **[Hindsight Memory](https://github.com/vectorize-io/hindsight)** (`live_cloud` + `local_mirror`) | Persistent multi-person entity memory, interactive disambiguation, teach-by-correction procedural rules, Excel column-schema memory, and cross-session fraud/discrepancy detection with `Why?` provenance. | `VendorSyncAI.Storage/HindsightClient.cs`, `EntityProfiles.cs`, `ProceduralRules.cs`, `VENDORSYNC_AI/backend/hindsight_memory.py` |
| **[Band AI Desktop](https://www.band.ai)** | Local Windows desktop AI companion environment running alongside VendorSync AI for desktop workflow orchestration, rapid prompt/agent iteration, and side-by-side verification of local-first automation tasks. | Local Windows desktop companion layer |
| **Local-First Runtime** (`Ollama · qwen3:8b`, `WebView2`, `openpyxl`, `pdfplumber`, `RapidOCR`) | Private on-device LLM reasoning, embedded split-screen browsing (`↗ Open in Chrome` CDP fallback), offline OCR for scanned cheques/PDFs, and formula-safe `.xlsx` read/write. | `VendorSyncAI.Desktop/`, `VENDORSYNC_AI/backend/excel_ops.py` |

### Hindsight Memory — Exactly What It Does
- **Persistent Multi-Person Entity Memory:** Stores distinct `VendorEntityProfile` records across sessions so multiple vendors and contacts never overwrite each other.
- **Interactive Multi-Person Disambiguation:** Searches Hindsight when given a partial cue (e.g., *"Fill Rahul's details"*), computes differentiating fields (company, city, phone last-4, email), and narrows across Chat or Voice turns until exactly **1** person matches before filling.
- **Teach-by-Correction Procedural Rules:** Captures field-mapping rules (`field_mapping_rule`) and formatting preferences (`format_preference`) via `retain` and applies them automatically to unseen portals via `recall` / `reflect`.
- **Excel Schema Memory:** Learns custom column headers (such as `Tax Reg No → GSTIN` and `Vendor Acct → Bank Account`) so future workbooks auto-map with zero repetition.
- **Cross-Session Fraud & Discrepancy Detection:** Compares incoming PDFs, photos, and form inputs against previously verified Hindsight records to raise **`HIGH RISK`** alerts whenever bank account numbers, IFSC codes, or GSTINs change — complete with masked digits and expandable **`Why?`** provenance citations on every auto-filled field.

### Band AI Desktop — Exactly What It Does
- **Desktop AI Workspace & Companion Environment:** Installed and configured locally on Windows alongside VendorSync AI to orchestrate local desktop workflows, iterate on prompts and agent behaviors, and verify local-first desktop automation tasks side-by-side.

### Local-First Runtime — Exactly What It Does
- **On-Device Reasoning (`Ollama · qwen3:8b`):** Zero-login local chat, natural-language extraction, and unmapped-header inference with `<think>` tag stripping (optional Gemini, Grok/xAI, and ChatGPT providers configurable in Settings with Windows DPAPI protection).
- **Offline Document OCR & Formula-Safe Excel:** `pdfplumber` handles digital PDFs, `rapidocr-onnxruntime` extracts scanned cheques/photos offline, and `openpyxl` writes rows directly to `.xlsx` files **without ever overwriting Excel formulas** (`=IF`, `=COUNTA`, `=SUM`).
- **Embedded Split-Screen Browser (`Microsoft.Web.WebView2`):** Isolated persistent profile (`%LOCALAPPDATA%\VendorSyncAI\webview2\default\`) with in-process CDP filling, PDF attachment, **`Cold Run`** toggle, and one-click **`↗ Open in Chrome`** fallback.

---

## Live Excel Auto-Fill & Sync

Connect any existing `.xlsx` workbook directly from the top **Connected Excel** bar (or create a brand-new workbook straight from Chat), send natural-language or numbered vendor details, drop PDFs/cheque photos (`pdfplumber` + offline `rapidocr-onnxruntime`), and write **formula-safe** rows (`openpyxl`) directly to disk while retaining vendor profiles and learned column mappings in Hindsight.

### Chat-to-Excel Sync (Connected Workbook + Saved Confirmation)
VendorSync AI connects to an existing Desktop workbook (`VANDERSYNC_AI.xlsx`), extracts all structured fields from `"Remember and add to excel: ..."`, retains the entity profile, and confirms the exact row written without ever triggering browser/Chrome autofill.

![Live Chat-to-Excel Sync with Connected Excel Pill](docs/media/excel_chat_sync.png)

### Filled Excel Workbook Verified on Disk (Auto-Created Headers & All 10 Columns)
Opening `VANDERSYNC_AI.xlsx` in Microsoft Excel confirms all 10 auto-created headers and every extracted value written verbatim — preserving any existing rows, formatting, and formulas (`=IF`, `=COUNTA`, `=SUM`).

![Filled VANDERSYNC_AI.xlsx Workbook Opened in Microsoft Excel](docs/media/excel_sheet_filled.png)

- **Single & Bulk Writes:** Supports `"Remember and add to excel: ..."`, numbered multi-vendor batches (`1. ... 2. ... 3. ...`), and copying saved Hindsight profiles into a new workbook (`"Fill this connected excel sheet with the same vendor details you saved for ..."`).
- **PDF / Photo OCR + Fraud Checks:** Drop supplier PDFs or scanned cheque images directly into Chat (`pdfplumber` + `rapidocr-onnxruntime`) to extract fields and verify GSTIN↔PAN, IFSC, and bank-change alerts before saving.
- **Formula-Safe & Schema-Aware:** Never overwrites Excel formulas, flags duplicate GSTINs, learns custom column headers in Hindsight (`Tax Reg No → GSTIN`, `Vendor Acct → Bank Account`), and falls back cleanly to `<name>_updated.xlsx` if Microsoft Excel holds a file lock.

---

## Visual Feature Showcase

### 1. Chat-First Workspace (3-Item Sidebar + Connected Excel + Built-In WebView2)
Minimal sidebar (`Chat`, `Memory & Rules`, `Settings`), Connected Excel pill (`Connect Excel`, `+ New Excel`, `Open in Excel`, `Disconnect`), single & bulk Chat-to-Excel creation and sync, paste/save link chips, and collapsible embedded WebView2 browser.

![Chat-First Workspace with Connected Excel and Built-in WebView2](docs/media/01_chat_first_workspace.png)

### 2. Cold Run vs. Hindsight Memory (11 / 11 Fields + 2 PDFs Verified)
Toggle **`Cold Run (Bypass Memory)`** to show the `0 / 11` baseline, then turn Hindsight ON to fill **11 / 11** KYC fields plus compliance attachments with green verification cards and expandable **`Why?`** provenance badges.

![Split-Screen WebView2 11 of 11 Fields Verified from Hindsight](docs/media/02_webview2_hindsight_verified.png)

### 3. `HIGH RISK` Bank-Change Fraud Guardrail
When an incoming bank account, IFSC code, or GSTIN differs from a previously verified Hindsight record, VendorSync AI halts review with a masked **`HIGH RISK`** alert citing the prior record and requiring explicit **`Acknowledge Risk`** human confirmation.

![High Risk Bank Details Changed Fraud Alert](docs/media/03_fraud_alert_guardrail.png)

### 4. Cross-Portal Procedural Rule Learning (`Learned Rule`)
On an unseen portal (`/procurement`) with different field labels and layout, VendorSync AI automatically applies procedural rules learned earlier — filling **7 / 7** fields plus attaching `ISO_27001_Certificate_VayuCloud.pdf` with full provenance.

![Cross-Portal Learned Rule Auto-Fill](docs/media/04_cross_portal_learned_rule.png)

### 5. Two-Way Excel Sync & `Fill in Browser →` Bridge
Maps custom workbook headers (`Tax Reg No → gstin`, `Vendor Acct → bank_account_number`), preserves existing formulas, protects locked open workbooks via `_updated.xlsx` fallback, and bridges any row straight into Browser Autopilot. All core Excel creation, single-row `"Remember and add to excel:"`, numbered multi-vendor batches, and Hindsight-to-Excel copying also run directly from Chat.

![Two-Way Excel Autopilot and Browser Bridge](docs/media/05_excel_autopilot.png)

---

## Demo Video

- **Public YouTube Walkthrough:** _Link placeholder — paste your public YouTube demo link here once uploaded._
- All live feature captures above are stored as lightweight PNG screenshots in `docs/media/`.

---

## Key Capabilities at a Glance

- **Excel-First Chat Routing:** `"Create an excel sheet called Vendors_Master.xlsx and add these 3 vendors: 1. ... 2. ... 3. ..."`, `"Remember and add to excel: ..."`, and `"Fill this connected excel sheet with the same vendor details you saved for ..."` execute directly against the connected `.xlsx` file and never fall through to Chrome autopilot.
- **Voice Mode (STT + TTS + Wave UI):** Smooth live-amplitude wave orb supporting spoken memory lookups (speaking clarifying disambiguation questions aloud) and spoken new-record entry to Excel or open web pages, with inline muted speaker/mic warnings.
- **Human-in-the-Loop Compliance Checks:** Deterministic GSTIN format + Indian state code (`36` = Telangana), GSTIN↔PAN consistency check, IFSC validation, and Hindsight bank-change detection before review.
- **C++17 Native File Watcher:** Sub-millisecond filesystem monitoring (`vendorsync_watcher.exe`) for incoming supplier JSON/PDF drops.

---

## Architecture Overview

- **`VendorSyncAI/` (.NET 10 WPF, `VendorSyncAI.slnx` — 14 projects):** `Core`, `Providers`, `Security`, `Storage` (`HindsightClient`, `EntityProfiles`, `ComplianceGuard`, `ProceduralRules`), `Tools` (`ChromeFormAutopilot`), `Voice`, and `Desktop` (`ChatView`, `ChatFirstWorkspace`, `ChatBrowserPane`, `MemoryView`, `MainWindow`, `WorkWindow`, `VoiceModeWindow`, and headless `VendorDeck`).
- **`VENDORSYNC_AI/backend/` (FastAPI on `:8000`):** Two-way Excel & OCR endpoints (`excel_ops.py`: `create-blank`, `inspect`, `fill`, `rows`, `extract-document`), field mapping, receipt logging, Hindsight cascade memory, and Ollama/cloud LLM adapter.
- **`VENDORSYNC_AI/native_watcher/` (C++17):** Sub-millisecond drop watcher (`vendorsync_watcher.exe`).
- **`VENDORSYNC_AI/automation/` (Playwright / Chrome CDP):** Real Chrome CDP fallback (`↗ Open in Chrome`) with DOM readback verification.
- **`VENDORSYNC_AI/portals/` (`:3001`) & `test_website/` (`:3010`):** Optional local mock supplier KYC (`/kyc`), Procurement (`/procurement`), and Live Inspector (`/inspector`) portals (`--demo-fixtures`).

---

## Quick Start

Prerequisites: Windows x64, .NET 10 SDK, Python 3.12, Node 22+, WebView2 Runtime, and [Ollama](https://ollama.com) (`ollama pull qwen3:8b`).

```powershell
# 1. Start local Ollama reasoning engine
ollama serve

# 2. Start backend, local portals & services (from VENDORSYNC_AI\)
.\VENDORSYNC_AI\start_all.ps1

# 3. Launch VendorSync AI Desktop (add --demo-fixtures for local :3010 test portals)
& ".\VendorSyncAI\src\VendorSyncAI.Desktop\bin\Release\net10.0-windows\VendorSyncAI.Desktop.exe"
```

To build from source first: `dotnet build VendorSyncAI\VendorSyncAI.slnx -c Release --no-incremental`.

Copy `VENDORSYNC_AI/backend/.env.example` to `VENDORSYNC_AI/backend/.env` and set `HINDSIGHT_API_KEY`, `HINDSIGHT_API_URL`, and `HINDSIGHT_BANK_ID=vendorsync-org-bank` to enable live Hindsight Cloud sync (otherwise local mirror runs automatically offline).

---

## Verification Snapshot

| Check | Status |
| --- | --- |
| Release Build (`VendorSyncAI.slnx -c Release --no-incremental`) | **PASS — `0 Warning(s), 0 Error(s)`** across 14 projects |
| Backend `pytest` (`test_excel_autopilot`, `test_enterprise`, `test_ollama_adapter`) | **PASS — `33 / 33`** |
| .NET `ExecutionProof.Tests` / `Voice.Tests` / `Desktop.Layout.Tests` | **PASS — `561 / 561` · `92 / 92` · `34 / 34`** |
| .NET `Desktop.Tests` (Chat-First, Compliance, Learning & DOM regression) | **PASS — `26 / 26`** targeted (`ChatFirstWorkspaceTests` + `ComplianceAndLearningTests`) |
| Live Chat-First Excel Sync (`openpyxl` disk readback) | **PASS — `1/1` single dual-save, `3/3` numbered batch, `3/3` copied to Excel #2, `0` Chrome hijacks** |
| Split-Screen WebView2 E2E (`:3010`, unsubmitted) | **PASS — Cold `0/11`, Hindsight `11/11 + 2 PDFs`, `HIGH RISK` bank alert, Procurement `7/7 + ISO PDF`** |
| C++ Native Watcher (`test_drop.py`) | **PASS — `.json` `219.6 us`, `.pdf` `191.8 us`** |
| Clean Shutdown | **PASS — `0` orphan processes, ports `8000` / `3001` / `3010` free** |

---

## Human-in-the-Loop Safety Promise

- **Zero Auto-Submit:** Never clicks Submit on supplier portals, Google Forms, or live websites — every fill pauses for explicit human review.
- **Formula-Safe & Secret-Safe:** Never overwrites Excel formulas, never logs raw bank/tax identifiers unmasked in alerts, and keeps `.env`, API keys, tokens, cookies, and `hindsight-mirror.json` strictly excluded via `.gitignore`.

## Useful Links

[Hindsight Repo](https://github.com/vectorize-io/hindsight) · [Hindsight Docs](https://hindsight.vectorize.io) · [Band AI Desktop](https://www.band.ai) · [VendorSync AI Issues](https://github.com/Anish-21-12-2007/VendorSync-AI/issues)

---

**Built by Anish Uppala** · [github.com/Anish-21-12-2007/VendorSync-AI](https://github.com/Anish-21-12-2007/VendorSync-AI)

*Persistent memory, deterministic compliance, and local-first execution — built for trustworthy vendor onboarding.*
