"""Shared Windows service contract. Configuration is restricted to loopback."""
from configparser import ConfigParser
import os
from pathlib import Path

ROOT = Path(__file__).resolve().parent
config = ConfigParser()
config.read(os.getenv("VENDORSYNC_CONFIG", ROOT / "services.ini"))
address = config["services"]
HOST = address["host"]
if HOST != "127.0.0.1":
    raise ValueError("VendorSync requires IPv4 loopback")
PORT = address.getint("backend")
API = f"http://{HOST}:{PORT}"
PORTALS_URL = f"http://{HOST}:{address.getint('portals')}"
WEBSITE = f"http://{HOST}:{address.getint('website')}"
DATA = Path(os.getenv("VENDORSYNC_DATA", ROOT / "data")).resolve()
HEADERS = {"X-VendorSync": os.environ["VENDORSYNC_TOKEN"]} if os.getenv("VENDORSYNC_TOKEN") else {}
