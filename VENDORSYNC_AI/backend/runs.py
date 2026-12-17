"""Single-worker, single-run controller. All transitions happen on FastAPI's event loop."""
import asyncio
import json
import os
import secrets
import subprocess
import time
from typing import Literal
from uuid import uuid4

from fastapi import APIRouter, Header, HTTPException
from fastapi.responses import StreamingResponse
from pydantic import BaseModel, Field

from config import PROJECT_DIR
from services import API, PORTALS_URL, WEBSITE
import receipts

PORTALS = ("portal-1", "portal-2", "portal-3")
TEST_FORMS = ("kyc", "procurement")
AUTOMATION = PROJECT_DIR / "automation"
router = APIRouter(prefix="/api/runs")


class Start(BaseModel):
    mode: Literal["portal-1", "portal-2", "portal-3", "kyc", "procurement", "full_demo"]
    voice: bool = False


class Answer(BaseModel):
    question_id: str
    answer: str = Field(min_length=1, max_length=4096)


class Event(BaseModel):
    step: Literal["opening_chrome", "scraping_dom", "recalling_hindsight", "filling_fields",
                  "waiting_for_human", "submitting", "rejection_detected", "learning_rule",
                  "retrying", "completed", "failed"]
    scrape_ms: float | None = None
    question: str | None = None
    key: str | None = None
    detail: str | None = None
    result: dict | None = None


class Controller:
    def __init__(self):
        self.listeners = set()
        self.task = None
        self.resetting = False
        self.token = None
        self.answer = None
        self.proc = None
        self.metrics = {}
        self.hints = {}
        self.receipt_folder = None
        self.question_curve = []
        self.fill_times = []
        self.clear()

    def clear(self, *, keep_metrics=False):
        if not keep_metrics:
            self.metrics.clear()
        self.state = dict(status="idle", active=False, paused=False, portal=None, step="idle", voice=False,
                          pending=None, scrape_ms=None, rejection=None, error=None,
                          results=[], history=[], mode=None, run_id=None)
        self.publish()

    def publish(self):
        if self.listeners:
            data = json.dumps(self.state)
            for queue in self.listeners:
                if queue.full():
                    queue.get_nowait()
                queue.put_nowait(data)

    def change(self, step, **values):
        self.state.update(step=step, **values)
        self.state["history"].append({"portal": self.state["portal"], "step": step})
        self.publish()

    def check_free(self):
        if self.state["active"] or self.resetting:
            raise HTTPException(409, "A run or reset is already in progress")

    def verify(self, token):
        if not self.token or not secrets.compare_digest(token, self.token):
            raise HTTPException(409, "Inactive runner")

    def start(self, req, *, attach=False):
        self.check_free()
        self.clear(keep_metrics=req.mode != "full_demo")
        self.metrics.pop(req.mode, None)
        self.state.update(active=True, status="running", mode=req.mode, voice=req.voice,
                          run_id=uuid4().hex, portal=PORTALS[0] if req.mode == "full_demo" else req.mode)
        self.change("starting")
        if attach:
            self.token = secrets.token_hex(24)
            self.last_sync = time.monotonic()
            self.task = asyncio.create_task(self.watch_cli())
        else:
            self.task = asyncio.create_task(self.execute(req))
        return self.state

    async def watch_cli(self):
        while self.state["step"] not in ("completed", "failed", "stopping"):
            if time.monotonic() - self.last_sync > 12:
                self.change("failed", error="Terminal runner disconnected")
                break
            await asyncio.sleep(.25)
        stopping = self.state["step"] == "stopping"
        if stopping:
            await asyncio.sleep(.6)
        self.finish("stopped" if stopping else self.state["step"])

    def finish(self, status):
        self.token = self.answer = None
        if status == "completed" and self.state["mode"] == "full_demo":
            self.question_curve.append(sum(item["questions_asked"] for item in self.state["results"]))
        self.state.update(status=status, active=False, paused=False, pending=None)
        if self.state["step"] != status:
            self.change(status)
        else:
            self.publish()

    async def execute(self, req):
        try:
            for portal in PORTALS if req.mode == "full_demo" else (req.mode,):
                if self.state["status"] == "stopping":
                    break
                self.token = secrets.token_hex(24)
                self.answer = None
                self.change("starting_portal", portal=portal, scrape_ms=None)
                origin = WEBSITE if portal in TEST_FORMS else PORTALS_URL
                cmd = [str(AUTOMATION / ".venv312/Scripts/python.exe"), "agent_runner.py",
                       "--backend-hil", "--portal", f"{origin}/{portal}",
                       "--api", API, "--no-local-voice"]
                if (req.mode == "full_demo" and portal == "portal-2") or portal == "procurement":
                    cmd.append("--demo-gstin-spacing")
                self.proc = subprocess.Popen(
                    cmd, cwd=AUTOMATION, env={**{k:v for k,v in os.environ.items() if not k.endswith("_API_KEY") and k != "VENDORSYNC_WEB_TOKEN"}, "VENDORSYNC_RUN_TOKEN": self.token},
                    creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
                )
                code = await asyncio.to_thread(self.proc.wait)
                self.proc = None
                if self.state["status"] == "stopping":
                    break
                if code or self.state["step"] != "completed":
                    raise RuntimeError(self.state["error"] or f"{portal} runner exited ({code})")
            status = "stopped" if self.state["status"] == "stopping" else "completed"
        except Exception as exc:
            status = "failed"
            self.state["error"] = str(exc)
        self.finish(status)

    async def stop(self):
        if self.state["active"]:
            self.change("stopping", status="stopping", pending=None, paused=False)
            # The runner cancels Playwright and closes its own Chrome context on the next sync.
            try:
                await asyncio.wait_for(asyncio.shield(self.task), 5)
            except TimeoutError:
                proc = self.proc
                if proc and proc.poll() is None:
                    if os.name == "nt":
                        await asyncio.to_thread(subprocess.run, ["taskkill", "/PID", str(proc.pid), "/T", "/F"],
                                                creationflags=subprocess.CREATE_NO_WINDOW)
                    if proc.poll() is None:
                        proc.kill()
                await self.task
        return self.state


runs = Controller()


@router.post("/start")
async def start(req: Start):
    return runs.start(req)


@router.post("/attach")
async def attach(req: Start):
    if req.mode not in PORTALS + TEST_FORMS:
        raise HTTPException(422, "A terminal runner handles one portal")
    runs.start(req, attach=True)
    return {"token": runs.token}


@router.get("/status")
async def status():
    return runs.state


@router.get("/stream")
async def stream():
    async def snapshots():
        queue = asyncio.Queue(maxsize=64)
        runs.listeners.add(queue)
        try:
            yield f"data: {json.dumps(runs.state)}\n\n"
            while True:
                try:
                    yield f"data: {await asyncio.wait_for(queue.get(), 15)}\n\n"
                except TimeoutError:
                    yield ": keepalive\n\n"
        finally:
            runs.listeners.discard(queue)
    return StreamingResponse(snapshots(), media_type="text/event-stream", headers={"Cache-Control": "no-cache"})


@router.post("/pause")
async def pause(paused: bool):
    if not runs.state["active"] or runs.state["status"] == "stopping":
        raise HTTPException(409, "No running workflow")
    runs.state.update(paused=paused)
    runs.publish()
    return runs.state


@router.post("/stop")
async def stop():
    return await runs.stop()


@router.post("/answer")
async def answer(req: Answer):
    pending = runs.state["pending"]
    if not pending or pending["id"] != req.question_id:
        raise HTTPException(409, "Question already answered or expired")
    if not req.answer.strip():
        raise HTTPException(422, "Enter a value")
    runs.answer = dict(id=req.question_id, value=req.answer.strip())
    runs.change("saving_answer", status="running", pending=None)
    return {"accepted": True}


@router.get("/sync")
async def sync(x_runner: str = Header()):
    runs.verify(x_runner)
    runs.last_sync = time.monotonic()
    return {"stop": runs.state["status"] == "stopping", "answer": runs.answer, "paused": runs.state["paused"]}


@router.post("/event")
async def event(req: Event, x_runner: str = Header()):
    runs.verify(x_runner)
    if runs.state["status"] == "stopping":
        raise HTTPException(409, "Stopping")
    s = runs.state
    if req.scrape_ms is not None:
        s["scrape_ms"] = req.scrape_ms
    if req.step == "waiting_for_human":
        hint = runs.hints.get(req.key)
        runs.answer = None
        s.update(status=req.step, pending=dict(id=uuid4().hex, question=req.question, key=req.key, hint=hint))
    elif req.step == "rejection_detected":
        s["rejection"] = dict(portal=s["portal"], message=req.detail, recovered=False)
    elif req.step == "completed":
        result = req.result
        if not result or not result.get("success"):
            raise HTTPException(422, "Missing successful result")
        if any(r["portal_name"] == s["portal"] for r in s["results"]):
            raise HTTPException(409, "Duplicate submission")
        if result.get("portal_name") != s["portal"] or not result.get("vendor_code"):
            raise HTTPException(422, "Invalid portal receipt")
        packet = receipts.save(result, s["run_id"], runs.receipt_folder)
        runs.fill_times.append(result["fill_ms"])
        result = {**packet, "success": True, "fields_mapped": result["fields_mapped"], "scrape_ms": result["scrape_ms"]}
        runs.metrics[s["portal"]] = dict(
            fields_mapped=result["fields_mapped"], missing_fields=result["questions_asked"],
            human_questions=result["questions_asked"], rejections=result["rejections_recovered"],
        )
        s["results"].append(result)
        if s["rejection"] and s["rejection"]["portal"] == s["portal"]:
            s["rejection"]["recovered"] = True
    elif req.step == "failed":
        s.update(error=req.detail, pending=None)
    runs.change(req.step)
    return {"pending": s["pending"], "paused": s["paused"]}
