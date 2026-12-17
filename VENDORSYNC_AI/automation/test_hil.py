"""Check live answer arbitration without microphone access or changes to company facts."""
import asyncio
import threading
import httpx

from backend_hil import BackendHil
from agent_runner import API, HEADERS


class FakeVoice:
    def __init__(self):
        self.ready = threading.Event()
        self.release = threading.Event()

    def speak(self, question):
        self.ready.set()

    def record_until_silence(self, cancelled):
        self.release.wait(3)
        return b"audio"

    def transcribe(self, audio):
        return "voice answer"


async def verify():
    async with httpx.AsyncClient(base_url=API, headers=HEADERS, timeout=12) as api:
        start = {"mode": "portal-1", "voice": True}
        token = (await api.post("/api/runs/attach", json=start)).raise_for_status().json()["token"]
        api.headers["X-Runner"] = token
        fake = FakeVoice()
        hil = BackendHil(api, fake)
        monitor = asyncio.create_task(hil.monitor())
        try:
            assert (await api.post("/api/runs/start", json=start)).status_code == 409
            first = asyncio.create_task(hil.ask("First", "gstin"))
            assert await asyncio.to_thread(fake.ready.wait, 3)
            qid = hil.pending
            assert (await api.post("/api/runs/pause?paused=true")).json()["paused"]
            assert (await api.get("/api/runs/sync")).json()["paused"]
            assert not (await api.post("/api/runs/pause?paused=false")).json()["paused"]
            response = await api.post("/api/runs/answer", json={"question_id": qid, "answer": "dashboard answer"})
            response.raise_for_status()
            assert await asyncio.wait_for(first, 3) == "dashboard answer"
            second = asyncio.create_task(hil.ask("Second", "pan"))
            while not hil.pending:
                await asyncio.sleep(.03)
            assert (await api.post("/api/runs/answer", json={"question_id": qid, "answer": "stale"})).status_code == 409
            fake.release.set()
            assert await asyncio.wait_for(second, 3) == "voice answer"
        finally:
            await api.post("/api/runs/stop")
            await asyncio.wait_for(monitor, 3)

        start["voice"] = False
        (await api.post("/api/runs/start", json=start)).raise_for_status()
        for _ in range(60):
            state = (await api.get("/api/runs/status")).json()
            if state["step"] == "opening_chrome":
                break
            await asyncio.sleep(.05)
        stopped = (await api.post("/api/runs/stop")).raise_for_status().json()
        assert stopped["status"] == "stopped" and not stopped["active"] and not stopped["pending"]
        print("PASS: duplicate start, stale response, both answer winners, stop and restart")


if __name__ == "__main__":
    asyncio.run(asyncio.wait_for(verify(), 30))

