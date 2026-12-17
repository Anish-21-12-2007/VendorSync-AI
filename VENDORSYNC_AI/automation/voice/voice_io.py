"""Lazy local Kokoro speech and faster-whisper microphone I/O.

Heavy inference packages and model weights are imported/loaded only after voice
mode is selected. The normal Stage 1 CLI never imports this module.
"""

from __future__ import annotations

import queue
import os
import threading
import time
from collections import deque
from dataclasses import dataclass
from typing import Any


SAMPLE_RATE = 16_000
TTS_SAMPLE_RATE = 24_000
WHISPER_MODEL = "large-v3-turbo"
FEMALE_VOICE = "af_heart"


@dataclass(frozen=True)
class WhisperDevicePlan:
    device: str
    compute_type: str
    cuda_devices: int


class VoiceIO:
    """Voice engine with lazy TTS/STT model initialization."""

    def __init__(
        self,
        *,
        silence_threshold: float = 0.008,
        trailing_silence_seconds: float = 0.9,
        start_timeout_seconds: float = 12.0,
        max_speech_seconds: float = 18.0,
    ) -> None:
        self.silence_threshold = silence_threshold
        self.trailing_silence_seconds = trailing_silence_seconds
        self.start_timeout_seconds = start_timeout_seconds
        self.max_speech_seconds = max_speech_seconds
        self._tts_pipeline: Any | None = None
        self._whisper_model: Any | None = None
        self._whisper_plan: WhisperDevicePlan | None = None
        self._tts_lock = threading.Lock()
        self._whisper_lock = threading.Lock()

    def _get_tts_pipeline(self) -> Any:
        if self._tts_pipeline is not None:
            return self._tts_pipeline
        with self._tts_lock:
            if self._tts_pipeline is None:
                try:
                    from kokoro import KPipeline
                except ImportError as exc:
                    raise RuntimeError(
                        "Kokoro is not installed. From automation, run "
                        "python -m pip install -r voice/requirements.txt."
                    ) from exc
                # af_heart is US English, hence Kokoro language code 'a'.
                device = "cpu"
                try:
                    import torch

                    if torch.cuda.is_available():
                        device = "cuda"
                except Exception:
                    pass
                try:
                    self._tts_pipeline = KPipeline(lang_code="a", device=device)
                except Exception as exc:
                    if device != "cuda":
                        raise
                    print(f"Kokoro CUDA initialization failed ({exc}); using CPU.")
                    self._tts_pipeline = KPipeline(lang_code="a", device="cpu")
        return self._tts_pipeline

    def speak(self, text: str) -> None:
        """Synthesize and play one or more short female-voice utterances."""
        cleaned = " ".join(str(text).split())
        if not cleaned:
            return
        try:
            import numpy as np
            import sounddevice as sd
        except ImportError as exc:
            raise RuntimeError(
                "Voice playback dependencies are missing. Install voice/requirements.txt."
            ) from exc

        pipeline = self._get_tts_pipeline()
        generated = False
        for _graphemes, _phonemes, audio in pipeline(cleaned, voice=FEMALE_VOICE, speed=1.04):
            if hasattr(audio, "detach"):
                audio = audio.detach().to("cpu").numpy()
            samples = np.asarray(audio, dtype=np.float32).reshape(-1)
            if samples.size == 0:
                continue
            generated = True
            sd.play(samples, samplerate=TTS_SAMPLE_RATE, blocking=True)
        if not generated:
            raise RuntimeError("Kokoro returned no speech audio")

    @staticmethod
    def whisper_device_plan() -> WhisperDevicePlan:
        """Detect CUDA without loading Whisper weights or allocating a model."""
        try:
            import ctranslate2
        except ImportError as exc:
            raise RuntimeError("CTranslate2 is missing; install voice/requirements.txt.") from exc
        try:
            count = int(ctranslate2.get_cuda_device_count())
        except Exception:
            count = 0
        if count > 0:
            return WhisperDevicePlan("cuda", "int8_float16", count)
        return WhisperDevicePlan("cpu", "int8", 0)

    @staticmethod
    def probe_microphone(duration_seconds: float = 0.35) -> dict[str, float | int]:
        """Open the default microphone briefly and report captured signal level."""
        try:
            import numpy as np
            import sounddevice as sd
        except ImportError as exc:
            raise RuntimeError(
                "Microphone dependencies are missing. Install voice/requirements.txt."
            ) from exc
        input_info = sd.query_devices(kind="input")
        sample_rate = int(round(float(input_info["default_samplerate"])))
        if int(input_info.get("max_input_channels", 0)) < 1:
            raise RuntimeError("No default microphone input device is available")
        frames = max(1, int(sample_rate * duration_seconds))
        recording = sd.rec(frames, samplerate=sample_rate, channels=1, dtype="float32")
        sd.wait()
        samples = np.asarray(recording, dtype=np.float32).reshape(-1)
        if samples.size != frames or not np.isfinite(samples).all():
            raise RuntimeError("Microphone probe returned invalid audio samples")
        rms = float(np.sqrt(np.mean(np.square(samples)))) if samples.size else 0.0
        return {
            "samples": int(samples.size),
            "rms": rms,
            "seconds": duration_seconds,
            "sample_rate": sample_rate,
        }

    def record_until_silence(self, cancelled: threading.Event | None = None) -> Any:
        """Record speech from the default microphone until trailing silence."""
        try:
            import numpy as np
            import sounddevice as sd
        except ImportError as exc:
            raise RuntimeError(
                "Microphone dependencies are missing. Install voice/requirements.txt."
            ) from exc

        input_info = sd.query_devices(kind="input")
        input_rate = int(round(float(input_info["default_samplerate"])))
        if int(input_info.get("max_input_channels", 0)) < 1:
            raise RuntimeError("No default microphone input device is available")
        block_frames = int(input_rate * 0.1)
        blocks: queue.Queue[Any] = queue.Queue(maxsize=80)

        def on_audio(indata: Any, _frames: int, _time_info: Any, _status: Any) -> None:
            block = indata[:, 0].copy()
            try:
                blocks.put_nowait(block)
            except queue.Full:
                try:
                    blocks.get_nowait()
                    blocks.put_nowait(block)
                except (queue.Empty, queue.Full):
                    pass

        captured: list[Any] = []
        pre_roll: deque[Any] = deque(maxlen=3)
        speech_started_at: float | None = None
        last_speech_at: float | None = None
        print("Listening… speak after the prompt; recording stops after a short pause.")
        with sd.InputStream(
            samplerate=input_rate,
            channels=1,
            dtype="float32",
            blocksize=block_frames,
            callback=on_audio,
        ):
            listen_started_at = time.monotonic()
            while True:
                if cancelled is not None and cancelled.is_set():
                    return None
                now = time.monotonic()
                if speech_started_at is None and now - listen_started_at >= self.start_timeout_seconds:
                    raise TimeoutError("No speech detected before the microphone timeout")
                try:
                    block = blocks.get(timeout=0.2)
                except queue.Empty:
                    continue

                rms = float(np.sqrt(np.mean(np.square(block))))
                now = time.monotonic()
                if speech_started_at is None:
                    if rms < self.silence_threshold:
                        pre_roll.append(block)
                        continue
                    speech_started_at = now
                    last_speech_at = now
                    captured.extend(pre_roll)
                captured.append(block)
                if rms >= self.silence_threshold:
                    last_speech_at = now

                if speech_started_at is None or last_speech_at is None:
                    continue
                if now - speech_started_at >= self.max_speech_seconds:
                    break
                speech_seconds = now - speech_started_at
                if speech_seconds >= 0.35 and now - last_speech_at >= self.trailing_silence_seconds:
                    break

        audio = np.concatenate(captured).astype(np.float32, copy=False)
        if input_rate != SAMPLE_RATE:
            source_positions = np.arange(audio.size, dtype=np.float64) / input_rate
            target_size = max(1, round(audio.size * SAMPLE_RATE / input_rate))
            target_positions = np.arange(target_size, dtype=np.float64) / SAMPLE_RATE
            audio = np.interp(target_positions, source_positions, audio).astype(np.float32)
        if audio.size < int(SAMPLE_RATE * 0.2):
            raise RuntimeError("The microphone captured too little speech")
        return audio

    def _get_whisper_model(self) -> Any:
        if self._whisper_model is not None:
            return self._whisper_model
        with self._whisper_lock:
            if self._whisper_model is not None:
                return self._whisper_model
            try:
                from faster_whisper import WhisperModel
            except ImportError as exc:
                raise RuntimeError(
                    "faster-whisper is not installed. From automation, run "
                    "python -m pip install -r voice/requirements.txt."
                ) from exc

            plan = self.whisper_device_plan()
            if plan.device == "cuda":
                try:
                    self._whisper_model = WhisperModel(
                        WHISPER_MODEL,
                        device="cuda",
                        compute_type="int8_float16",
                    )
                    self._whisper_plan = plan
                    print("faster-whisper: large-v3-turbo on CUDA (int8_float16)")
                    return self._whisper_model
                except Exception as exc:
                    print(f"CUDA Whisper initialization failed ({exc}); falling back to CPU int8.")

            self._whisper_model = WhisperModel(
                WHISPER_MODEL,
                device="cpu",
                compute_type="int8",
                cpu_threads=max(1, int(os.getenv("VENDORSYNC_WHISPER_CPU_THREADS", "4"))),
            )
            self._whisper_plan = WhisperDevicePlan("cpu", "int8", plan.cuda_devices)
            print("faster-whisper: large-v3-turbo on CPU (int8)")
            return self._whisper_model

    def transcribe(self, audio: Any) -> str:
        """Transcribe a 16 kHz float32 microphone buffer with large-v3-turbo."""
        model = self._get_whisper_model()
        segments, _info = model.transcribe(
            audio,
            language="en",
            beam_size=5,
            condition_on_previous_text=False,
            vad_filter=True,
            vad_parameters={"min_silence_duration_ms": 250},
        )
        return " ".join(segment.text.strip() for segment in segments if segment.text.strip()).strip()

    def listen_and_transcribe(self) -> str:
        return self.transcribe(self.record_until_silence())

    def ask(self, question: str) -> str:
        """Speak the prompt, record the reply, and return its transcript."""
        self.speak(question)
        return self.listen_and_transcribe()
