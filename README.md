# VendorSync AI

[VendorSync AI repository](https://github.com/Anish-21-12-2007/VendorSync-AI)

Native .NET 10 WPF procurement workspace for Windows redesigned into a **Chat-First AI Workspace** featuring a **3-item minimal sidebar**, **Connected Excel pill** with **single & bulk Chat-to-Excel sync**, **copying saved Hindsight profiles into new Excel sheets**, **PDF/Photo OCR extraction**, a **collapsible built-in WebView2 browser** with **`↗ Open in Chrome`** fallback, **multi-person Hindsight disambiguation**, local **Ollama (`qwen3:8b`)**, minimal glowing-circle & animated-wave **Voice UI**, FastAPI backend, and C++ native file watcher.

## Demo Video & Screenshots

- **[Watch Full 68s Demo Video (MP4)](docs/media/vendorsync_demo.mp4)**

### VendorSync AI — Memory & Rules
![VendorSync AI Memory & Rules](docs/media/01_hero_vendorsync.png)

### Cross-Chat Hindsight Memory Recall
![Cross-Chat Hindsight Memory Recall](docs/media/02_memory_recall.png)

### Fixed Floating Chat Bar
![Fixed Floating Chat Bar](docs/media/02_floating_chat.png)

### Redesigned Minimal Voice UI (Circle + Animated Waves)
![Redesigned Minimal Voice UI](docs/media/03_voice_ui.png)

### 11-Field Supplier Form Auto-Filled via Chrome CDP (Unsubmitted)
![11-Field Supplier Form Auto-Filled via Chrome CDP](docs/media/03_chrome_11fields_filled.png)

### Browser Autopilot Verification (`11 verified in Chrome`)
![Browser Autopilot Verification](docs/media/04_autopilot_verified.png)

## Architecture Overview

- **`VendorSyncAI/` (.NET 10 WPF Desktop)** — Native Windows workspace (`VendorSyncAI.slnx`, 14 projects): `Core`, `Providers`, `Security`, `Storage` (incl. `EntityProfiles`, `ComplianceGuard`, `ProceduralRules`, `HindsightClient`), `Tools` (`ChromeFormAutopilot`), `Voice`, and `Desktop` (`ChatView` + `ChatFirstWorkspace` + `ChatBrowserPane` WebView2 split pane, `MemoryView`, `MainWindow`, `WorkWindow`, `VoiceModeWindow`, and headless `VendorDeck`).
- **`VENDORSYNC_AI/backend/` (FastAPI on `:8000`)** — Field mapping, two-way Excel & OCR endpoints (`excel_ops.py`: `openpyxl`, `pdfplumber`, `rapidocr-onnxruntime`, `POST /api/excel/create-blank`, `/inspect`, `/fill`, `/rows`, `/api/extract-document`), dossier management, receipt logging, Hindsight Cloud (`live_cloud`) + `local_mirror` cascade memory, and Ollama/cloud LLM adapter.
- **`VENDORSYNC_AI/native_watcher/` (C++17)** — Sub-millisecond filesystem watcher (`vendorsync_watcher.exe`) for incoming supplier JSON/PDF drops.
- **`VENDORSYNC_AI/automation/` (Playwright / Chrome CDP)** — Connects to real Chrome over CDP to scrape, map, fill fields, attach PDFs, and verify DOM readback without auto-submitting.
- **`VENDORSYNC_AI/portals/` (`:3001`) & `test_website/` (`:3010`)** — Optional loopback mock portals and KYC/Procurement/Inspector test site (`--demo-fixtures`).

## Key Features

- **Chat-First Workspace (3-Item Sidebar)** — All daily work happens directly inside **Chat** alongside a clean 3-item navigation sidebar (**Chat**, **Memory & Rules**, **Settings**):
  - **Connected Excel Pill**: click **`Connect Excel (.xlsx)`** / **`+ New Excel`** (or ask in Chat) to link a workbook, view live column/row summary, open directly in Microsoft Excel, or disconnect.
  - **Paste & Save Link Bar**: paste any website or Google Form URL to open inside the built-in browser, save reusable link chips, and manage saved links inline.
  - **Drag-and-Drop / Attach in Chat**: drop `.pdf`, `.png`, `.jpg`, `.jpeg`, or `.xlsx` files right into Chat with inline confirmation cards (`Fill Connected Excel` | `Fill Open Website` | `Fill Both`) and lock-safe retry alerts.
- **Single & Bulk Excel Sync from Chat (`Excel-First Routing`)** — Prompts targeting Excel/sheets take strict priority over browser autofill (never hijacked by Chrome autopilot):
  - **Create & Connect**: `"Create an excel sheet called Vendors.xlsx"` (or topic-aware sheets like student contacts) creates a formatted `.xlsx` on disk (`POST /api/excel/create-blank`) and connects it immediately.
  - **Dual Remember & Add**: `"Remember and add to excel: Name ..., Company ..., Phone ..., Email ..., GSTIN ..., PAN ..., Bank Account ..., IFSC ..., City ..."` extracts all fields, saves a distinct `VendorEntityProfile` to Hindsight Cloud / Local Mirror, and appends the row directly to the connected `.xlsx`.
  - **Multi-Row Numbered Lists**: `"Create an excel sheet called Vendors_Master.xlsx and add these 3 vendors: 1. ... 2. ... 3. ..."` creates the workbook, splits every numbered/bulleted entry, retains each profile in Hindsight, and writes every row in one turn.
  - **Copy Saved Hindsight Profiles Into New Excel Sheets**: `"Fill this connected excel sheet with the same vendor details you saved for Rahul Sharma, Rahul Reddy, and Priya Nair"` or `"Fill this excel with all saved vendors from Hindsight"` writes every matched profile into the connected workbook.
  - **Formula-Safe & Lock-Safe (`openpyxl`)**: **never overwrites formulas** (`=IF(...)`, `=COUNTA(...)`), flags duplicate GSTINs, learns custom column mappings in Hindsight, and falls back to `<name>_updated.xlsx` with a clear retry notice when Microsoft Excel holds a file lock.
- **PDF / Photo OCR Extraction & Compliance Guardrails** — Fast open-source stack (`pdfplumber` + offline `rapidocr-onnxruntime` + optional `qwen3:8b`):
  - `POST /api/extract-document` extracts structured vendor fields from digital PDFs, scanned PDFs, and photos/cheques, then runs GSTIN format + state-code checks, GSTIN↔PAN consistency, IFSC validation, and **`HIGH RISK: Bank details changed from previously verified record`** fraud alerts (masked digits + prior record citation).
- **Collapsible Built-In WebView2 Browser (`↗ Open in Chrome` Fallback)** — Embedded `Microsoft.Web.WebView2` right pane (`ChatBrowserPane`, isolated profile under `%LOCALAPPDATA%\VendorSyncAI\webview2\default\`) opens pasted/saved links inside the app by default with compact toolbar (`←`, `→`, `↻`, URL bar, **`Auto-Fill Page`**, **`Cold Run`**, and **`↗ Open in Chrome`** fallback). External Chrome CDP is used only when clicked or explicitly requested in Chat — **Submit is always manual**.
- **Multi-Person Hindsight Disambiguation Loop (Chat & Voice)** — Stores each person/vendor as a distinct `VendorEntityProfile` in Hindsight Cloud (`live_cloud`) + local mirror. When a lookup matches 2+ people (e.g., `"Fill Rahul's details"`), it computes the clearest differentiating fields (city, company, phone last-4, email) and asks a short clarifying question (spoken aloud in Voice Mode), narrowing across turns until exactly 1 match remains before auto-filling Excel or the open webpage.
- **Split-Screen Compliance Controls & Procedural Rules** — Includes **`Cold Run (Bypass Memory)`** demo toggle, Teach-by-Correction **`Save Rule` / `Ignore`** prompts (`field_mapping_rule`, `format_preference`, `compliance_policy`), expandable **`Why?`** provenance pills, and live run stats.
- **100% VendorSync AI Rebrand & Minimal `V` Logo** — Solution (`VendorSyncAI.slnx`), all 14 `.csproj` projects, namespaces, executable (`VendorSyncAI.Desktop.exe`), packaging manifest, multi-resolution `VendorSync.ico` / `VendorSync.svg`, sidebar emblem, tray tooltip, floating bar, and docs branded as **VendorSync AI**.
- **Redesigned Floating Chat Bar & Minimal Voice UI** — DPI-safe rounded floating chat capsule with aligned controls and wrapped scrollable responses, plus a minimal Voice UI (`VoiceWaveOrbControl`) featuring a single centered glowing circle surrounded by smooth audio waves driven in real time by live mic amplitude / audio level, Mute & Stop controls, and inline OS audio muted/volume warnings.
- **Chat-to-CDP 11-Field Autofill** — Parses structured `Label: Value` vendor blocks and natural overrides, saves facts to Hindsight Cloud, and fills all 11 fields visibly via Chrome CDP — including both PDF attachments (`GST_Registration_VayuCloud.pdf` and `Cancelled_Cheque_VayuCloud.pdf`) — with DOM readback verification and **without auto-submitting**.
- **Hindsight Cloud Cascade Memory** — Organizes retained knowledge into five layers (`user_identity`, `workflow_pref`, `enterprise_rule`, `document`, `form_fact`) backed by Hindsight Cloud (`live_cloud`, bank `vendorsync-org-bank`) with an offline `local_mirror` fallback.
- **Local Ollama (`qwen3:8b`)** — Connects to local Ollama on `http://127.0.0.1:11434` by default with zero login required and `<think>` tag stripping. Optional cloud providers (Gemini, Grok/xAI, ChatGPT) can be configured in Settings with Windows DPAPI encryption.
- **C++ Native Watcher & FastAPI Backend** — Monitors incoming JSON/PDF drops with sub-millisecond latency (`vendorsync_watcher.exe`) alongside the managed FastAPI backend and optional loopback test portal (`http://127.0.0.1:3010/`).

## Build and Launch

Prerequisites: Windows x64, .NET 10 SDK, Python 3.12, Node 22+, WebView2, and Ollama (`ollama serve`, `ollama pull qwen3:8b`).

~~~powershell
Set-Location VENDORSYNC_AI
py -3.12 -m venv backend\.venv312
py -3.12 -m venv automation\.venv312
backend\.venv312\Scripts\python.exe -m pip install -r backend\requirements.txt
automation\.venv312\Scripts\python.exe -m pip install -r automation\requirements.txt
automation\.venv312\Scripts\python.exe -m playwright install chromium
backend\.venv312\Scripts\python.exe seed_samples.py
.\native_watcher\build.ps1
Set-Location ..\VendorSyncAI
dotnet build VendorSyncAI.slnx -c Release
dotnet test VendorSyncAI.slnx -c Release --no-build
Set-Location ..
& ".\VendorSyncAI\src\VendorSyncAI.Desktop\bin\Release\net10.0-windows\VendorSyncAI.Desktop.exe"
~~~

Append `--demo-fixtures` to launch the optional local Supplier KYC (`http://127.0.0.1:3010/kyc`), Procurement (`http://127.0.0.1:3010/procurement`), and Live Inspector (`http://127.0.0.1:3010/inspector`) portals.

## Verification Snapshot

- Release build (`VendorSyncAI.slnx`): **`0 Warning(s), 0 Error(s)`** across all 14 projects
- .NET Release tests: `ExecutionProof` **`561 / 561`**, `Voice` **`92 / 92`**, `Layout` **`34 / 34`**, `Desktop` targeted Chat-First + Compliance + DOM regression **`26 / 26`** *(incl. `ChatFirstWorkspaceTests` covering remember-and-add, create + 3 numbered vendors, copying saved Hindsight profiles into a second `.xlsx`, multi-person disambiguation, WebView2 vs. Chrome routing, and Voice Mode routing)*
- Python backend/stack tests (`pytest`): **`33 / 33` passed** *(incl. `create-blank`, `pdfplumber`, `rapidocr-onnxruntime` cheque OCR, GSTIN↔PAN & bank-change fraud alerts, formula-safe `.xlsx` fill, duplicate GSTIN, locked-file `_updated.xlsx` fallback, and Hindsight column-mapping learning)*
- C++ native watcher (`test_drop.py`): **PASS** (`.json` `219.6 us`, `.pdf` `191.8 us`, startup + overflow rescan OK)
- **Live Chat-First Excel Sync (`VendorSyncAI.Desktop.exe` + `openpyxl` readback)**: Single `"Remember and add to excel:"` **`1/1` row** (all 10 columns), Create + 3 numbered vendors **`3/3` rows**, Copy from saved Hindsight profiles to Excel #2 **`3/3` rows**, **`CHROME_AUTOPILOT_HIJACK=False`**
- **Split-Screen WebView2 Live E2E (`:3010`, unsubmitted)**: Cold Run **`0 / 11`**, Hindsight ON **`11 / 11` + 2 PDFs**, Fraud Guard **`HIGH RISK` masked bank-change alert**, Cross-Portal Learned Rule on `:3010/procurement` **`7 / 7` + ISO PDF** (`Accounts email` via `Learned Rule`), **`↗ Open in Chrome`** fallback verified
- `Ollama (qwen3:8b)`: **Live reply verified** on `http://127.0.0.1:11434` (no `<think>` tag leakage)
- `Hindsight Cloud`: **Live `HTTP 200` on `vendorsync-org-bank`** (`live_cloud` verified; plain-chat auto-retain & fresh-chat recall verified, Cloud + Local Mirror delete sync fixed)
- `Clean Shutdown`: **`0` orphan `VendorSyncAI*` / `msedgewebview2` processes, ports `8000` / `3001` / `3010` free**

## Configuration & Security

- Copy `VENDORSYNC_AI/backend/.env.example` to `VENDORSYNC_AI/backend/.env` (or configure `VendorSyncAI/.env` locally) and set `HINDSIGHT_API_KEY`, `HINDSIGHT_API_URL`, and `HINDSIGHT_BANK_ID=vendorsync-org-bank`.
- `.env`, `.env.*`, API keys, tokens, cookies, and `hindsight-mirror.json` are excluded in `.gitignore` and must never be committed.
- See [VendorSyncAI/docs/USER_GUIDE.md](VendorSyncAI/docs/USER_GUIDE.md) and [VendorSyncAI/docs/VENDORSYNC_VERIFICATION.md](VendorSyncAI/docs/VENDORSYNC_VERIFICATION.md) for details.
