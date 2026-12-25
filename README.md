# VendorSync AI

[VendorSync AI repository](https://github.com/Anish-21-12-2007/VendorSync-AI)

Native .NET 10 WPF procurement workspace for Windows featuring the electric-indigo **`V` logo**, fixed **Floating Chat Bar**, minimal glowing-circle & animated-wave **Voice UI**, **Hindsight Cloud** cross-chat memory, local **Ollama (`qwen3:8b`)**, FastAPI backend, C++ native file watcher, and **Chrome CDP** 11-field supplier form autopilot.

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

- **`VendorSyncAI/` (.NET 10 WPF Desktop)** — Native Windows workspace (`VendorSyncAI.slnx`, 14 projects): `Core`, `Providers`, `Security`, `Storage`, `Tools`, `Voice`, and `Desktop` (including `MainWindow`, `WorkWindow` Floating Chat Bar, `VoiceModeWindow` + `VoiceWaveOrbControl`, and `VendorDeck` status bar).
- **`VENDORSYNC_AI/backend/` (FastAPI on `:8000`)** — Field mapping, dossier management, receipt logging, Hindsight Cloud (`live_cloud`) + `local_mirror` cascade memory, and Ollama/cloud LLM adapter.
- **`VENDORSYNC_AI/native_watcher/` (C++17)** — Sub-millisecond filesystem watcher (`vendorsync_watcher.exe`) for incoming supplier JSON/PDF drops.
- **`VENDORSYNC_AI/automation/` (Playwright / Chrome CDP)** — Connects to real Chrome over CDP to scrape, map, fill fields, attach PDFs, and verify DOM readback without auto-submitting.
- **`VENDORSYNC_AI/portals/` (`:3001`) & `test_website/` (`:3010`)** — Optional loopback mock portals and KYC/Procurement/Inspector test site (`--demo-fixtures`).

## Key Features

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
- .NET Release tests: `ExecutionProof` **`561 / 561`**, `Voice` **`92 / 92`**, `Layout` **`34 / 34`**, `Desktop` **`500 / 502`** on full pass + **`25 / 25`** targeted `HindsightAgentTests` *(1 live-desktop compositor flake)*
- Python backend/stack tests (`pytest`): **`30 / 30` passed**
- C++ native watcher (`test_drop.py`): **PASS** (`.json` `225.7 us`, `.pdf` `226.5 us`, startup + overflow rescan OK)
- `Ollama (qwen3:8b)`: **Live reply verified** on `http://127.0.0.1:11434` (no `<think>` tag leakage)
- `Hindsight Cloud`: **Live `HTTP 200` on `vendorsync-org-bank`** (`live_cloud` verified; plain-chat auto-retain & fresh-chat recall verified, canary deleted `138 → 137`)
- `Chrome / Playwright CDP`: **KYC `11/11` fields + 2 PDFs & Procurement `7/7` fields + ISO PDF verified via DOM readback (unsubmitted)**
- `Clean Shutdown`: **`0` orphan processes, ports `8000` / `3001` / `3010` free**

## Configuration & Security

- Copy `VENDORSYNC_AI/backend/.env.example` to `VENDORSYNC_AI/backend/.env` (or configure `VendorSyncAI/.env` locally) and set `HINDSIGHT_API_KEY`, `HINDSIGHT_API_URL`, and `HINDSIGHT_BANK_ID=vendorsync-org-bank`.
- `.env`, `.env.*`, API keys, tokens, cookies, and `hindsight-mirror.json` are excluded in `.gitignore` and must never be committed.
- See [VendorSyncAI/docs/USER_GUIDE.md](VendorSyncAI/docs/USER_GUIDE.md) and [VendorSyncAI/docs/VENDORSYNC_VERIFICATION.md](VendorSyncAI/docs/VENDORSYNC_VERIFICATION.md) for details.
