# VendorSync AI browser automation (Stage 1)

The automation uses Playwright's Chromium engine and direct DOM inspection. It stores learned browser state in persistent profile folders under `automation/chrome_profiles/`; `browser_prefs.profile_name` (or `preferred_profile` or `profile`) from `/api/map-fields` selects the profile for that run. No screenshot loop or local voice model is loaded.

## Setup on Windows

From `VENDORSYNC_AI\automation` in PowerShell:

```powershell
py -m venv .venv
.\.venv\Scripts\Activate.ps1
python -m pip install --upgrade pip
pip install -r requirements.txt
playwright install chromium
```

The project runs on supported Python 3.10+ versions. Install the browser once per Python environment with `playwright install chromium`.

## Run against the local backend and portal

Start the FastAPI backend at `http://localhost:8000`, then run:

```powershell
python agent_runner.py --portal http://localhost:3001/portal-1 --name "Apex Corp"
```

Use `--portal-name portal-1` to override the identifier sent to the API, `--api http://localhost:8000` to change the backend, and `--headless` to hide Chromium. The default is a visible Chromium window. The agent sends field descriptions to `POST /api/map-fields`, asks for unmapped values in the terminal, learns answers at `/api/learn-answer`, and reports portal validation failures to `/api/learn-rejection` before retrying once.

The `/api/map-fields` response should be JSON with `mapped_values` keyed by field `id`, `name`, or returned `selector`, plus `missing_fields` as field names or objects containing an `id`, `name`, or `label`. For example:

```json
{
  "mapped_values": {"vendor_name": "Apex Corp", "account_type": "company"},
  "missing_fields": [{"id": "contact_email", "label": "Contact email"}],
  "browser_prefs": {"profile_name": "Procurement-Admin"}
}
```

`/api/learn-answer` receives `portal_name`, the field identity (`field_id`, `field_name`, `field_label`), `question`, and `answer`. `/api/learn-rejection` receives `portal_name`, the portal's exact `error_message`, and the current `failed_payload`; return the corrected form values in `corrected_payload` using the same field keys.

PDF controls use a `*.pdf` from `VENDORSYNC_AI\data\pdfs`, preferring real supplier documents and using the clearly marked `demo-only-vendor-document.pdf` only as a local fallback. Keep the demo file out of live submissions. The standalone harness uses this same folder, so it verifies the configured upload path.

## Optional local voice mode (Stage 2)

Text mode remains the default and does not import Kokoro, faster-whisper, or audio libraries. The Stage 1 environment can stay on its existing Python version. The Kokoro reference package supports Python 3.10 through 3.13, so create a separate voice environment with Python 3.12:

```powershell
py -3.12 -m venv voice\.venv
.\voice\.venv\Scripts\python.exe -m pip install --upgrade pip
.\voice\.venv\Scripts\python.exe -m pip install -r voice\requirements.txt
.\voice\.venv\Scripts\python.exe -m playwright install chromium
```

Kokoro on Windows may also need the eSpeak-NG runtime installed, as described in the Kokoro Windows installation notes.

Then start the runner with `--voice`:

```powershell
.\voice\.venv\Scripts\python.exe agent_runner.py --portal http://localhost:3001/portal-1 --name "Apex Corp" --voice
```

Voice mode lazily loads Kokoro-82M with the `af_heart` voice and faster-whisper `large-v3-turbo` only when needed. Whisper selects CUDA with `int8_float16` when CTranslate2 reports a CUDA device, otherwise it uses CPU `int8`. If voice dependencies, audio playback, or the microphone fail, missing-field questions fall back to terminal input. Use `--no-local-voice` to explicitly keep text mode.

For a quick audio-device check that does not load the large Whisper model:

```powershell
.\voice\.venv\Scripts\python.exe voice\voice_self_test.py
```

This speaks one short Kokoro line, briefly opens the microphone, and reports the detected Whisper device plan. Add `--transcribe` to speak a prompt, record a short response, load `large-v3-turbo`, and exercise actual transcription; that option may download model weights and use substantial memory/compute, especially on CPU-only machines. CUDA inference also requires a compatible NVIDIA driver and CTranslate2 CUDA runtime libraries on `PATH`.

## Standalone end-to-end check

With the dependencies and Chromium installed:

```powershell
.\.venv\Scripts\python.exe test_harness.py
```

or run it through the agent CLI:

```powershell
.\.venv\Scripts\python.exe agent_runner.py --standalone-test
```

The harness starts temporary portal and API servers, launches headless Chromium with a temporary persistent profile, uploads the demo PDF from `VENDORSYNC_AI\data\pdfs`, and supplies a mock human answer. It confirms that a whitespace-invalid GSTIN is rejected, sent to the learning endpoint, corrected, and accepted on retry. DOM extraction time is reported separately from navigation time.
