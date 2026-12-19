"""Private loopback stack for integration tests. No real credentials or user data."""
from contextlib import contextmanager, ExitStack
from pathlib import Path
from tempfile import TemporaryDirectory
import os
import secrets
import socket
import subprocess
import time

import httpx

ROOT = Path(__file__).resolve().parent


@contextmanager
def stack(*, live=False):
    with TemporaryDirectory(prefix="vendorsync-") as folder, ExitStack() as cleanup:
        data = Path(folder)
        (data / "incoming").mkdir()
        config = data / "services.ini"
        with ExitStack() as sockets:
            services = {}
            for name in ("backend", "portals", "website"):
                listener = sockets.enter_context(socket.socket())
                listener.bind(("127.0.0.1", 0))
                services[name] = listener.getsockname()[1]
            config.write_text("[services]\nhost=127.0.0.1\n" + "".join(
                f"{name}={port}\n" for name, port in services.items()))
        if live:
            from services import config as shared
            services = {name: shared["services"].getint(name) for name in services}
            for port in services.values():
                with socket.socket() as listener:
                    listener.bind(("127.0.0.1", port))
            config = ROOT / "services.ini"
        token = secrets.token_hex(32)
        env = {k: v for k, v in os.environ.items() if not k.endswith("_API_KEY")}
        env.update(VENDORSYNC_CONFIG=str(config), VENDORSYNC_DATA=folder,
                   VENDORSYNC_MANAGED="1", VENDORSYNC_DEMO_FIXTURES="1", VENDORSYNC_HEADLESS="1", PYTHONUTF8="1",
                   VENDORSYNC_TOKEN=token, VENDORSYNC_WEB_TOKEN=secrets.token_hex(32), LLM_PROVIDER="local", COLD_START_MODE="true")

        env.update(VENDORSYNC_HINDSIGHT_ENV="1" if live else "0", HINDSIGHT_API_URL="https://api.hindsight.ai",
                   HINDSIGHT_BANK_ID="vendorsync-video-check" if live else "vendorsync-org-bank")

        def terminate(proc):
            if proc.poll() is None:
                subprocess.run(["taskkill", "/F", "/T", "/PID", str(proc.pid)],
                               capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW)
                proc.wait(10)

        def launch(directory, *args, out=subprocess.DEVNULL):
            proc = subprocess.Popen(args, cwd=ROOT / directory, env=env, stdout=out, stderr=subprocess.STDOUT,
                                    creationflags=subprocess.CREATE_NO_WINDOW)
            cleanup.callback(terminate, proc)
            return proc

        if live:
            (ROOT / ".runtime").mkdir(exist_ok=True)
        log = cleanup.enter_context((ROOT / ".runtime/cloud-backend.log").open("a", encoding="utf8")) if live else subprocess.DEVNULL
        launch("backend", ROOT / "backend/.venv312/Scripts/python.exe", "main.py", out=log)
        launch("portals", "node.exe", "server.js")
        launch("test_website", "node.exe", "server.mjs")
        api = cleanup.enter_context(httpx.Client(base_url=f"http://127.0.0.1:{services['backend']}",
                                                headers={"X-VendorSync": token}, trust_env=False, timeout=15))
        for _ in range(160 if live else 80):
            try:
                if api.get("/api/health").raise_for_status().json()["status"] == "ok":
                    break
            except httpx.TransportError:
                pass
            time.sleep(.2)
        else:
            raise AssertionError("Backend startup failed")
        yield data, api, launch, env, services

