"""Opt-in runner channel. Only the backend arbitrates answers, including local input."""
import asyncio
import os
import sys
import threading

import httpx


class BackendHil:
    def __init__(self, client, voice):
        self.client = client
        self.voice = voice
        self.audio_lock = threading.Lock()
        self.pending = None
        self.winner = None

    async def emit(self, step, **data):
        res = await self.client.post("/api/runs/event", json={"step": step, **data})
        res.raise_for_status()
        snapshot = res.json()
        while snapshot.get("paused"):
            await asyncio.sleep(.12)
            snapshot = (await self.client.get("/api/runs/sync")).raise_for_status().json()
            if snapshot["stop"]:
                raise asyncio.CancelledError()
        return res.json()["pending"]

    async def monitor(self):
        while True:
            response = await self.client.get("/api/runs/sync", timeout=5)
            response.raise_for_status()
            state = response.json()
            if state["stop"]:
                return
            answer = state["answer"]
            if not state.get("paused") and answer and self.pending == answer["id"] and not self.winner.done():
                self.winner.set_result(answer["value"])
            await asyncio.sleep(0.15 if self.pending else 0.45)

    async def offer(self, qid, value):
        if self.pending != qid or not value.strip():
            return
        res = await self.client.post("/api/runs/answer", json={"question_id": qid, "answer": value})
        if res.status_code == 200 and self.pending == qid and not self.winner.done():
            self.winner.set_result(value.strip())

    async def keyboard(self, qid):
        if not sys.stdin or not sys.stdin.isatty():
            return
        if os.name == "nt":
            import msvcrt
            text = ""
            while self.pending == qid:
                if not msvcrt.kbhit():
                    await asyncio.sleep(0.03)
                    continue
                c = msvcrt.getwch()
                if c in ("\x00", "\xe0"):
                    msvcrt.getwch()
                elif c == "\r":
                    print()
                    await self.offer(qid, text)
                    text = ""
                elif c == "\b" and text:
                    print("\b \b", end="", flush=True)
                    text = text[:-1]
                elif c.isprintable():
                    print(c, end="", flush=True)
                    text += c
        else:
            import select
            while self.pending == qid:
                if select.select([sys.stdin], [], [], 0)[0]:
                    await self.offer(qid, sys.stdin.readline())
                await asyncio.sleep(0.05)

    async def ask(self, question, key):
        pending = await self.emit("waiting_for_human", question=question, key=key)
        qid = self.pending = pending["id"]
        loop = asyncio.get_running_loop()
        self.winner = loop.create_future()
        print(question, flush=True)
        keyboard = asyncio.create_task(self.keyboard(qid))
        cancelled = threading.Event()

        def speak_and_listen():
            try:
                with self.audio_lock:
                    if cancelled.is_set():
                        return
                    self.voice.speak(question)
                    if cancelled.is_set():
                        return
                    audio = self.voice.record_until_silence(cancelled)
                    if cancelled.is_set():
                        return
                    transcript = self.voice.transcribe(audio)
                if not cancelled.is_set() and transcript:
                    asyncio.run_coroutine_threadsafe(self.offer(qid, transcript), loop).result()
            except Exception as exc:
                if not cancelled.is_set():
                    print(f"Voice unavailable ({exc}). Use the dashboard or keyboard.")

        if self.voice:
            threading.Thread(target=speak_and_listen, daemon=True).start()
        try:
            return await self.winner
        finally:
            self.pending = None
            cancelled.set()
            keyboard.cancel()
            await asyncio.gather(keyboard, return_exceptions=True)

    async def run(self, agent):
        work = asyncio.create_task(agent)
        monitor = asyncio.create_task(self.monitor())
        try:
            done, _ = await asyncio.wait([work, monitor], return_when=asyncio.FIRST_COMPLETED)
            if work in done:
                await self.emit("completed", result=work.result())
            else:
                monitor.result()
        except Exception as exc:
            try:
                await self.emit("failed", detail=str(exc)[:500] or type(exc).__name__)
            except httpx.HTTPError:
                pass
            raise
        finally:
            for task in (monitor, work):
                task.cancel()
            await asyncio.gather(monitor, work, return_exceptions=True)
