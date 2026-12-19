# VendorSync AI

[VendorSync AI repository](https://github.com/Anish-21-12-2007/VendorSync-AI)

Native .NET 10 WPF procurement workspace for Windows. The desktop manages FastAPI and the C++ file watcher. Browser Autopilot uses Chrome DevTools Protocol (CDP). The optional local fixtures use Node and Playwright. Hindsight retains facts, preferences and portal rules. A local mirror supports offline runs.

## Demo Video & Screenshots

- **[Watch Full 90s Demo Video (MP4)](docs/media/vendorsync_demo.mp4)**

### VendorSync AI Memory & Rules
![VendorSync AI Memory & Rules](docs/media/01_hero_vendorsync.png)

### Cross-Chat Hindsight Memory Recall
![Cross-Chat Hindsight Memory Recall](docs/media/02_memory_recall.png)

### 11-Field Supplier Form Auto-Filled via Chrome CDP
![11-Field Supplier Form Auto-Filled via Chrome CDP](docs/media/03_chrome_11fields_filled.png)

### Browser Autopilot Hindsight Verification
![Browser Autopilot Hindsight Verification](docs/media/04_autopilot_hindsight_verified.png)

## Key features

- **Chat-to-CDP 11-field autofill** — Paste multi-line `Label: Value` / `- Label: Value` vendor details or issue natural overrides (e.g., `"for Name go for Tony ok"`) directly in Chat. `HindsightWorkspace.cs` filters out conversational instructions (`IsConversationalInstruction`, `IsLikelyRawFieldAnswer`), parses strictly line-by-line with canonical key mapping (`ExtractChatFormAnswers`, `CanonicalizeChatFieldKey`) so values never bleed across lines, validates field types and local `.pdf` paths (`IsValidLocalAttachmentPath`), saves facts to Hindsight Cloud, and fills all 11 inputs visibly via Chrome CDP — including both PDF attachments via `DOM.setFileInputFiles` — with DOM readback verification and without auto-submitting.
- **Hindsight cascade memory** — Organizes retained knowledge into five layers (`user_identity`, `workflow_pref`, `enterprise_rule`, `document`, `form_fact`) backed by Hindsight Cloud (`live_cloud`, bank `vendorsync-org-bank`) with an offline `local_mirror` (`hindsight-mirror.json`) fallback. Cross-chat recall resolves user identity, preferences, and supplier facts immediately in new threads.
- **Dynamic Chrome profiles** — Reads Chrome's `Local State` metadata dynamically (`ChromeProfiles`) to resolve learned or requested profiles by name or alias without hardcoding emails, launches with isolated flags, and connects over CDP (`chrome://inspect/#remote-debugging` or explicit debugging port) only when permitted.
- **Local Ollama (`qwen3:8b`)** — Connects to local Ollama on `http://127.0.0.1:11434` by default (reusing a running server or starting the installed per-user daemon) and warms `qwen3:8b` with a 4,096-token context and 30-minute keep-alive. Optional cloud providers (Gemini, Grok/xAI, ChatGPT) can be configured via Settings with Windows DPAPI encryption.

## Quick demo (11-field Chat-to-CDP autofill)

1. Ensure Ollama is running on port `11434` with `qwen3:8b` pulled (`ollama pull qwen3:8b`).
2. Build and launch the desktop with local fixture portals:

   ~~~powershell
   Set-Location KYNOVELT
   dotnet build KYNOVELT.slnx -c Release --no-incremental
   Set-Location ..
   & ".\KYNOVELT\src\KYNOVELT.Desktop\bin\Release\net10.0-windows\KYNOVELT.Desktop.exe" --demo-fixtures
   ~~~

3. Verify the local test portal responds at [http://127.0.0.1:3010/](http://127.0.0.1:3010/) (`HTTP 200`).
4. In **Chat / Assistant**, paste an 11-field `Label: Value` vendor block (legal name, signatory name, email, phone, GSTIN, PAN, registered address, bank account number, IFSC code, GST certificate `.pdf` path, and cancelled cheque/bank letter `.pdf` path). Try a natural override such as `"for Name go for Tony ok"` — conversational instructions are ignored while structured overrides update the targeted field.
5. Inspect Chrome at `http://localhost:3010/`: all 9 text fields and 2 PDF file inputs are populated and verified via DOM readback, **left unsubmitted**.
6. Open a new chat thread and say `"Hi"` to confirm cross-chat memory recall from Hindsight Cloud.

> Local build verification snapshot: Release build `0 Warning(s), 0 Error(s)`, `HindsightAgentTests` `23/23` passed, `11/11` live Chrome CDP DOM fields verified with both PDFs attached, `0` instruction leakage, form unsubmitted. Note: keep `DEMO_ASSETS/` (screenshots and MP4 demo recordings), `.env`, `VERIFY/`, and `SKYDIVE/` out of source control (excluded in `.gitignore`).

## Build and launch

Use Windows x64, .NET 10 SDK, Python 3.12, Node 22 or newer, WebView2 and Visual Studio with Desktop development with C++. From the root in PowerShell, provision the environments on a fresh checkout.

~~~powershell
Set-Location VENDORSYNC_AI
py -3.12 -m venv backend\.venv312
py -3.12 -m venv automation\.venv312
backend\.venv312\Scripts\python.exe -m pip install -r backend\requirements.txt
automation\.venv312\Scripts\python.exe -m pip install -r automation\requirements.txt
automation\.venv312\Scripts\python.exe -m playwright install chromium
backend\.venv312\Scripts\python.exe seed_samples.py
.\native_watcher\build.ps1
Set-Location ..\KYNOVELT
dotnet build -c Release
Set-Location ..
& ".\KYNOVELT\src\KYNOVELT.Desktop\bin\Release\net10.0-windows\KYNOVELT.Desktop.exe"
~~~

The binary retains its internal name for compatibility. No external dashboard or login is required. Use **Settings → Restart services** to restart owned services. Adopted processes keep their own configuration and lifetime. Addresses come from [services.ini](VENDORSYNC_AI/services.ini). Keep IPv4 loopback and select unused ports.

## Optional fixture walkthrough

Append `--demo-fixtures --isolated-demo` to the launch command for this walkthrough. Normal startup leaves both fixture servers off and hides their controls.

1. In **Autopilot** choose **Run all three** for Apex, NovaTech and Vertex. Choose **Use hint** for the sample dossier. Voice mode uses the desktop voice engine.
2. Repeat to compare the question counts. The first full run introduces a space in the sample GSTIN to exercise NovaTech validation. Subsequent runs use the learned rule.
3. **Memory & Rules** displays recall, reflection and retention. **Audit & Receipts** opens local confirmations.
4. **Company Dossier → Import Company Dataset** replaces the supplier. **Settings → API Keys & Providers** stores optional keys with Windows DPAPI. See the [operator guide](KYNOVELT/docs/USER_GUIDE.md) for formats and voice setup.

## Assistant and Browser Autopilot

Normal startup opens the dashboard and starts the managed services. Choose **Chat / Assistant** for text or voice, or **Browser Autopilot** for a visible form. For a synthetic **Memory & Rules** example, start the executable with `--isolated-demo`. It uses temporary local data and no cloud credentials. Use synthetic answers during demonstrations. Chrome, the active chat transcript and editable fields can display real data.

The desktop reads `KYNOVELT/.env` and standalone FastAPI reads `VENDORSYNC_AI/backend/.env`. Set `HINDSIGHT_BANK_ID=vendorsync-org-bank` in both. Saved dashboard Hindsight credentials override the desktop file for both managed processes. At the default HTTPS endpoint the backend can also read its own key. A Local Mirror result means the answer is available on that device without confirmed cloud retention. The desktop and backend keep separate local mirrors. Cloud indexing can take time.

The desktop starts with local Ollama and `qwen3:8b` by default. Install Ollama for Windows and pull the model once with `ollama pull qwen3:8b`. The app reuses a running local server or starts the installed per-user server. It requests a 4,096-token context and a 30-minute keep-alive. No chat login is needed. Voice mode uses the installed quantized CPU recognizer when available with Ollama. **Voice & Audio** provides controls for draft-only input and spoken replies.

For optional cloud replies, use **Settings → API Keys & Providers** or set `GEMINI_API_KEY`, `GROK_API_KEY` or `XAI_API_KEY` in the desktop file. Quick setup uses `gemini-2.5-flash` at https://generativelanguage.googleapis.com or `grok-3-mini` at https://api.x.ai/v1. ChatGPT sign-in is optional. Windows DPAPI protects keys saved through Settings. Local history, mirrors and supplier files are sensitive. Hindsight receives recall queries, taught facts and uploaded content. Connected model providers can receive recalled context.

Teach a Chrome preference with “Open Chrome, select the Example User account, and search tea”. A later “Search coffee” resolves that profile again. Use “use Perplexity profile from now on” to replace a saved preference. A matching profile must exist. Navigation verification and form automation with a learned account require permission at `chrome://inspect/#remote-debugging`. Enable it only for the session, approve the connection in Chrome, then disable it after testing. With no learned profile the app uses separate visible Chrome storage. Say or type “Fill Form 1”, answer each question, then try “Fill Form 2”. Use YYYY-MM-DD for dates. Submission is a separate action.

The desktop suite includes live Hindsight tests that write the requested identity and Chrome preference to the configured bank. Set `VENDORSYNC_VERIFY_PUBLIC_FORMS=1` to exercise both public presets with synthetic data in temporary Chrome without submitting.

## Release checks with isolated memory

Run the desktop with `--isolated-demo --live-check` to exercise local chat, both Google Forms and synthetic speech through the Windows output device. It opens visible Chrome, uses sample answers, leaves both forms unsubmitted and exits. Add `--demo-fixtures` to run the loopback website check instead. Add `--profiles-only` without fixtures for the profile check. It looks up Perplexity in Chrome’s real profile list, uses disposable Chrome directories for public Bing searches, then checks the profile path. This check expects Profile 3 on the development machine. The usual Chat search command uses Google. Status and durations go to `%TEMP%\vendorsync-live-<process id>.txt`. Run each mode separately with the desktop closed.

## Verification

See the [verification report and file inventory](KYNOVELT/docs/VENDORSYNC_VERIFICATION.md) for measured results and test prerequisites.

Close the app before rebuilding. Native Windows tests require an unlocked desktop and exclusive foreground input. Optional speech archives, dedicated Calculator tests and symlink privileges have separate prerequisites.

~~~powershell
Set-Location KYNOVELT
dotnet build -c Debug
dotnet build -c Release
dotnet test -c Release --no-build -m:1 --filter "FullyQualifiedName!~LiveCloudConnectivityAndCrossChatHiAnishRecall&FullyQualifiedName!~LearnedChromeProfilePreferenceResolvesFromLocalState"
Set-Location ..\VENDORSYNC_AI
backend\.venv312\Scripts\python.exe -m pytest backend -q
.\native_watcher\build.ps1
backend\.venv312\Scripts\python.exe native_watcher\test_drop.py
~~~

Pytest launches Stage 1, Chromium and human-answer checks. The desktop integration suite uses temporary ports and storage. For a native UI measurement append `--demo-fixtures --isolated-demo --benchmark` to the launch command. It uses synthetic hints, runs two sequences, writes .runtime/<id>/benchmark.json and closes. The working set is measured in bytes for WPF only.

With the desktop closed, run the two optional cloud checks from VENDORSYNC_AI. These send synthetic data to a dedicated Hindsight bank named `vendorsync-video-check`. Use the bundled demo dossier and synthetic documents. The commands require free ports and a local Hindsight key. Temporary receipts and test history are verified before cleanup.

~~~powershell
automation\.venv312\Scripts\python.exe test_website\verify_cloud.py
backend\.venv312\Scripts\python.exe native_watcher\test_drop.py --live
~~~

## Enterprise testing website

Launch with `--demo-fixtures` to access [localhost:3010](http://localhost:3010/). The desktop starts [Supplier KYC](http://127.0.0.1:3010/kyc), [Procurement](http://127.0.0.1:3010/procurement) and the [live inspector](http://127.0.0.1:3010/inspector). Change website in services.ini to move the service. Use **Open testing website** for manual testing or **Test KYC** and **Test procurement** for browser automation.

Start from a cold demo for the validation exercise. The procurement run deliberately inserts an extra space when no GSTIN rule is recalled. The site checks it, records the rejection and accepts the corrected retry. Repeat to verify zero questions. Payment terms include net30. The sample purchase order is PO-2026-1042.

Clear Test Submissions removes only the site's attempt history. It preserves the Hindsight mirror, receipts and CSV. The inspector grants local viewers read access to active supplier fields. Keep the site on loopback and use synthetic data. Bank account numbers are masked in submission records. Files are validated in memory and only filenames are logged.

## Preparing a new repository

Run ./Prepare-Source.ps1 from the workspace root to export a timestamped, uncommitted source tree under artifacts. The script avoids the original nested repository and reference folders, rejects large files and initializes an empty Git history without a remote. No API keys, private uploads or downloaded speech weights are needed. Keep the demo dossier synthetic and use the import control for new company data.
