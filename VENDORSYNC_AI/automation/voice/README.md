# Optional local voice I/O

This module is loaded only with `agent_runner.py --voice`. It uses Kokoro-82M's `af_heart` voice for speech and faster-whisper `large-v3-turbo` for microphone transcription. Recording starts automatically and stops after a pause. A failed speaker, microphone, or transcription path falls back to the terminal prompt.

Use a separate Python 3.12 environment because the Kokoro version in the project reference supports Python 3.10 through 3.13. Run these commands from `VENDORSYNC_AI\automation`:

```powershell
py -3.12 -m venv voice\.venv
.\voice\.venv\Scripts\python.exe -m pip install --upgrade pip
.\voice\.venv\Scripts\python.exe -m pip install -r voice\requirements.txt
.\voice\.venv\Scripts\python.exe -m playwright install chromium
```

Install the eSpeak-NG Windows runtime if Kokoro reports that its phonemizer is unavailable. The first Kokoro use downloads its model and voice data. The first spoken answer loads the Whisper model; on CUDA it uses `int8_float16`, otherwise CPU `int8` with four threads by default. Override the CPU thread count with `VENDORSYNC_WHISPER_CPU_THREADS`.

Run the brief device and audio smoke check:

```powershell
.\voice\.venv\Scripts\python.exe voice\voice_self_test.py
```

It speaks one short line, records a brief microphone sample, and checks the CTranslate2 CUDA plan without loading Whisper weights. Add `--transcribe` to test a real spoken reply through `large-v3-turbo`; this downloads model weights if needed and can use substantial CPU time and memory.
