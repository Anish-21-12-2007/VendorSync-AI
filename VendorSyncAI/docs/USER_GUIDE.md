# VendorSync AI operator guide

[VendorSync AI repository](https://github.com/Anish-21-12-2007/VendorSync-AI)

Follow the [desktop setup](../../README.md). A green dot indicates a running service. If startup fails, verify the ports and environments, then restart owned services from Settings.

## Supplier operations

**Company Dossier → Import Company Dataset** replaces active facts. Supply one company per file. JSON supports the nested sample company profile or flat fields such as legal_name, corporate_email, gstin, pan, phone and bank_account_number. Keep identifiers as strings. CSV accepts a single supplier row or key,value pairs. Searchable PDFs need one labeled fact per line separated by an equals sign or colon. Scans require OCR.

Drop supplemental records in **VENDORSYNC_AI/data/incoming**. Review their status before selecting **Promote to Active Facts** to merge. Auto-promotion is for trusted files when idle. Check inbox entries received during a run and promote them manually. Place upload PDFs in **data/pdfs**. Use names such as GST, PAN, ISO, SOC2, W9 and bank letter. Replace files when switching suppliers. Unmatched fields may use the marked demo PDF.

**Browser Autopilot** opens forms in visible Chrome. Use Chat to provide labeled answers or correct previous answers. Review the fields in Chrome before choosing Submit.

With `--demo-fixtures`, **Autopilot** also offers headless sample runs. Answer the amber question using a hint, typing or Voice mode. The first accepted answer is retained. Pause takes effect at a runner checkpoint. Stop cancels the workflow. Emergency stop latches the workspace. Start a new Assistant conversation to re-enable it.

**Memory & Rules** displays layer and provenance. In fixture mode, Reset restores sample facts and clears learned rules. **Audit & Receipts** opens JSON packets. Summaries are saved alongside each packet and data/submissions_history.csv indexes the submissions.

**Settings → API Keys & Providers** manages optional Hindsight and LLM keys. Use a dedicated Hindsight bank and provider-compatible model. Changing the Hindsight destination requires re-entering its key. At the default cloud URL the backend reads HINDSIGHT_API_KEY from backend/.env first. Forgetting saved credentials removes the procurement vault only. Restart owned services after changing the file. Existing Assistant profiles are separate. Choose **Assistant, voice & appearance** for the original assistant configuration.

## Local testing website

Launch with `--demo-fixtures` and open **Autopilot → Open testing website** for the [local testing portal](http://127.0.0.1:3010/). Run **Test procurement** to exercise validation and **Test KYC** for supplier and bank documents. Live inspector shows current facts, confirmations, filenames and rejected submissions. Clearing test submissions leaves the supplier and desktop audit trail intact. Use synthetic data. Local processes can access the inspector.

## Assistant

Chat opens with the local Ollama model. Use **Settings → API Keys & Providers** to switch providers. With the voice pack installed, automatic recognition uses the CPU alongside Ollama. In Voice mode, **Start Listening** sends recognized speech to the selected provider. To review first, enable the draft-only option. Typed chat stays silent. Use the sidebar Autopilot button to return to procurement.

## Finding your way around

- Start a new task with **Ctrl+N**. Type in the composer and press **Ctrl+Enter** to send. Use **Ctrl+B** to hide or show the sidebar.
- During a task, expand the activity row to see every step. Select a step to inspect the result and any available verification evidence. The time beside each step measures that step only.
- Select the CPU or RAM indicator to open **System monitor**. Both readings cover the whole PC. Choose **Lite** for less motion.
- Choose **Floating bar** to work over another app. Use **Pause** or **Stop** to control the task. If a request needs approval, choose **Review** to inspect it. A recording has its own timer and Stop control.
- To restore the app while working elsewhere, open **Settings → General**, enable global keyboard shortcuts and check the registration status. The default open shortcut is **Ctrl+Alt+Space**. If you change it to **Alt+Space**, check for conflicts with other apps or Windows. This shortcut restores the window.
- Press **Ctrl+Shift+F12** with the main window, Voice Core or the floating bar focused for emergency stop. To use emergency stop outside the app, check the registered global shortcut in **Settings → General**.

## 2. Connecting Your Model Provider

Open **Settings → Providers** (or click **Connect AI** in the top bar):

- **OpenAI / OpenAI-Compatible Profiles:** Select **OpenAI** (or custom OpenAI-compatible endpoint), enter your model ID (such as `gpt-6-luna`), and paste your API key into the masked password box.
- **Anthropic Claude / Google Gemini:** Built-in BYOK presets are available in the provider selector.
- **ChatGPT Plan Sign-In:** Use **Continue with ChatGPT** for the official browser-driven sign-in flow.
- **Credential Storage:** Credentials are **session-only by default**. Opting in to **Remember key** encrypts the key with Windows DPAPI for your current Windows user only.

---

## 3. Permission Modes & Elevation

VendorSync AI enforces every model action through its local security dispatcher. Models cannot grant themselves permissions.

| Mode | Behavior | Best For |
| :--- | :--- | :--- |
| **Read Only** (floating bar) | Restricts the task to inspection. | Exploring a project. |
| **Ask** | Prompts before actions. Supports **Hands-Free Voice Approval** (say *"allow"*, *"approve"*, *"deny"*, or *"always"* while Voice Mode is active). | Interactive desktop & coding tasks with step-by-step control. |
| **Auto** (Approve for Me) | Runs routine actions automatically and requests review for higher impact actions. | Repetitive tasks in an approved workspace. |
| **Full** (`Full Access`) | Permits routine file, CLI, and enabled Computer Use actions within your authorized scope. High-impact actions still prompt unless Owner Mode is enabled. | Trusted multi-step autonomous workflows. |
| **Zero-Approval Owner Mode** | Opt-in toggle in **Settings → Permissions & Apps** (applies only in **Full Access**). Skips routine in-app confirmation prompts on your personal PC while Windows UAC/security boundaries remain active. | Hands-off personal PC automation. |

### Running as Administrator
Windows UIPI prevents standard-user apps from sending input to elevated windows (such as Task Manager, elevated terminals, or admin installers). If you need VendorSync AI to automate an elevated app, click **Restart VendorSync AI as Administrator** in **Settings → Permissions & Apps**.

---

## 4. Voice Setup (Whisper Turbo, Parakeet & Kokoro TTS)

Select **Voice core** on the home screen. Use the expand button in the compact window to see the current state and caption. **Mute mic** controls input, **Interrupt** stops a reply and **Switch to typing** returns to the composer.

Open **Settings → Voice & Audio** to see the current speech engine and speaker. Check whether cloud transcription is enabled before sharing microphone audio.

1. **Local voice with Ollama**
   Choose Automatic recognition and install SenseVoice with the multilingual voice option. The local assistant uses SenseVoice on the CPU when available. Voice activity detection waits for 1.1 seconds of silence. Short commands such as “Hi” can be shorter than 200 ms. The voice pack supplies Silero activity detection and Kokoro synthesis. Windows speech synthesis is the fallback.
2. **Other recognition options**
   The English download offers Whisper Small EN or Parakeet. In other provider modes, automatic recognition can also detect an optional Whisper Turbo model at `%LOCALAPPDATA%\VendorSyncAI\models\whisper\ggml-large-v3-turbo-q8_0.bin`.
3. **Custom Vocabulary & Names:**
   - Add domain terms, project names, or corrections (one per line, or `heard -> intended` such as `git hub -> GitHub`) in **Custom Vocabulary & Names** to bias transcription accuracy.
4. **3-Second Mic Diagnostic:**
   - Click **3-second Mic Diagnostics Test** to verify your microphone input level (peak dBFS) and active STT engine before starting a voice session.

---

## 5. Example Unified Prompts

With **Full Access** and **Computer Use + Vision** enabled, try prompts like:

- **Desktop Automation:**
  > *"Open Notepad, write a short release checklist, and save it to Desktop as checklist.txt."*
- **Chrome Profiles & Web Navigation:**
  > *"Open Chrome with my Work profile and navigate to https://github.com/Anish-21-12-2007/VendorSync AI."*
- **Coding + Live Preview:**
  > *"Create a dark-mode portfolio page in website/, start a local HTTP server, open it in Edge, take a screenshot to verify the layout, and then stop the server."*
- **Native MP4 Screen Recording:**
  > *"Start a screen recording, open Calculator and compute 42 * 19, then stop the recording."*

---

## 6. Quick Troubleshooting

| Symptom | Cause | Fix |
| :--- | :--- | :--- |
| Mouse/keyboard actions don't reach an app | Target window is running as Administrator | Use **Restart VendorSync AI as Administrator** in **Settings → Permissions & Apps**. |
| Voice recognition misses custom names | Model lacks domain context | Add names or `wrong -> right` rules in **Settings → Voice & Audio → Custom Vocabulary & Names**. |
| Whisper Turbo not listed as active | Model file missing or misnamed | Verify `ggml-large-v3-turbo-q8_0.bin` is in `%LOCALAPPDATA%\VendorSync AI\models\whisper\`. |
| Vision capture skips or shows blank | Target minimized or screen locked | Keep the desktop unlocked and target window visible on the active monitor. |
| Embedded browser preview fails to open | Edge WebView2 Runtime missing | Install the Microsoft Edge WebView2 Evergreen Runtime (only needed for embedded previews). |
