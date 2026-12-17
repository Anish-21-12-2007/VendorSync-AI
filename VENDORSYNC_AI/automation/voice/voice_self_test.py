"""Quick local voice check; full Whisper inference is opt-in."""

from __future__ import annotations

import argparse
import sys
import time
from pathlib import Path

if __package__ in {None, ""}:
    sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from voice.voice_io import VoiceIO


def main() -> int:
    parser = argparse.ArgumentParser(description="Check Kokoro playback and the local mic/CUDA pipeline")
    parser.add_argument(
        "--transcribe",
        action="store_true",
        help="Also record a short spoken phrase and load large-v3-turbo for real transcription",
    )
    args = parser.parse_args()
    voice = VoiceIO(start_timeout_seconds=8, max_speech_seconds=8)

    try:
        started = time.perf_counter()
        voice.speak("VendorSync voice test. af heart is ready.")
        print(f"Kokoro af_heart playback: OK ({time.perf_counter() - started:.2f}s)")
    except Exception as exc:
        print(f"Kokoro playback check failed: {exc}")
        return 1

    try:
        mic = voice.probe_microphone()
        print(f"Microphone capture: OK ({mic['samples']} samples at {mic['sample_rate']} Hz)")
    except Exception as exc:
        print(f"Microphone check failed: {exc}")
        return 1

    try:
        plan = voice.whisper_device_plan()
    except Exception as exc:
        print(f"Whisper runtime check failed: {exc}")
        return 1
    if plan.device == "cuda":
        print(f"Whisper device check: CUDA available ({plan.cuda_devices}); target int8_float16")
    else:
        print("Whisper device check: CUDA unavailable; CPU int8 fallback selected (model remains unloaded)")

    if args.transcribe:
        try:
            voice.speak("Please say: VendorSync voice test is working.")
            transcript = voice.listen_and_transcribe()
            if not transcript:
                raise RuntimeError("No words were transcribed")
            print(f"large-v3-turbo transcript: {transcript}")
        except Exception as exc:
            print(f"Whisper microphone transcription failed: {exc}")
            return 1
    else:
        print("Quick check only; pass --transcribe to load large-v3-turbo and test live speech recognition.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
