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

## Key Features

- **100% VendorSync AI Rebrand & Minimal `V` Logo** — Renamed solution (`VendorSyncAI.slnx`), all 14 `.csproj` projects, namespaces, executable (`VendorSyncAI.Desktop.exe`), multi-resolution `VendorSync.ico` / `VendorSync.svg`, sidebar emblem, tray tooltip, floating bar, and docs to **VendorSync AI**.
- **Redesigned Floating Chat Bar & Minimal Voice UI** — DPI-safe rounded floating chat capsule with aligned controls and wrapped scrollable responses, plus a minimal Voice UI (`VoiceWaveOrbControl`) featuring a single centered glowing circle surrounded by smooth audio waves driven in real time by live mic amplitude / audio level with clean Mute & Stop controls.
- **Chat-to-CDP 11-Field Autofill** — Parses structured `Label: Value` vendor blocks and natural overrides, saves facts to Hindsight Cloud, and fills all 11 fields visibly via Chrome CDP — including both PDF attachments (`GST_Registration_VayuCloud.pdf` and `Cancelled_Cheque_VayuCloud.pdf`) — with DOM readback verification and **without auto-submitting**.
- **Hindsight Cloud Cascade Memory** — Organizes retained knowledge into five layers (`user_identity`, `workflow_pref`, `enterprise_rule`, `document`, `form_fact`) backed by Hindsight Cloud (`live_cloud`, bank `vendorsync-org-bank`) with an offline `local_mirror` fallback.
- **Local Ollama (`qwen3:8b`)** — Connects to local Ollama on `http://127.0.0.1:11434` by default with zero login required. Optional cloud providers (Gemini, Grok/xAI, ChatGPT) can be configured in Settings with Windows DPAPI encryption.
- **C++ Native Watcher & FastAPI Backend** — Monitors incoming JSON/PDF drops with sub-millisecond latency (`vendorsync_watcher.exe`) alongside the managed FastAPI backend and optional loopback test portal (`http://127.0.0.1:3010/`).

## Build and Launch

Prerequisites: Windows x64, .NET 10 SDK, Python 3.12, Node 22+, WebView2, and Ollama (`ollama pull qwen3:8b`).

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
Set-Location ..
& ".\VendorSyncAI\src\VendorSyncAI.Desktop\bin\Release\net10.0-windows\VendorSyncAI.Desktop.exe"
~~~

Append `--demo-fixtures` to launch the optional local Supplier KYC (`http://127.0.0.1:3010/kyc`), Procurement (`http://127.0.0.1:3010/procurement`), and Live Inspector (`http://127.0.0.1:3010/inspector`) portals.

## Verification Snapshot

- Release build (`VendorSyncAI.slnx`): **`0 Warning(s), 0 Error(s)`** across all 14 projects
- `VendorSyncAI.Voice.Tests`: **`85/85` passed**
- `VendorSyncAI.Desktop.Layout.Tests` (Voice UI & Floating Bar): **`2/2` passed**
- `VendorServicesTests`: **`2/2` passed**
- `HindsightAgentTests` + `OllamaWorkspaceTests` + `WorkWindowClampBounds`: **`30/30` passed**
- `Ollama (qwen3:8b)`: **Live reply verified (`OLLAMA_READY`)**
- `Hindsight Cloud`: **Live `HTTP 200` on `vendorsync-org-bank` (`81` memories recalled)**
- `Chrome / Playwright 11-Field KYC`: **`11/11` fields + both PDFs verified via DOM readback (`● Connected`, unsubmitted)**
- `Clean Shutdown`: **`0` orphan processes, port `3010` free**

## Configuration & Security

- Copy `VendorSyncAI/.env.example` to `VendorSyncAI/.env` and set `HINDSIGHT_API_KEY`, `HINDSIGHT_API_URL`, and `HINDSIGHT_BANK_ID=vendorsync-org-bank`.
- `.env`, API keys, tokens, cookies, and `hindsight-mirror.json` are excluded in `.gitignore` and must never be committed.
- See [VendorSyncAI/docs/USER_GUIDE.md](VendorSyncAI/docs/USER_GUIDE.md) and [VendorSyncAI/docs/VENDORSYNC_VERIFICATION.md](VendorSyncAI/docs/VENDORSYNC_VERIFICATION.md) for details.
