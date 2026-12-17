"""Persistent Playwright Chromium profiles for VendorSync AI."""

from __future__ import annotations

import os
import re
from dataclasses import dataclass
from pathlib import Path
from typing import Any

from playwright.async_api import BrowserContext, Page, async_playwright


AUTOMATION_DIR = Path(__file__).resolve().parent
PROFILE_ROOT = AUTOMATION_DIR / "chrome_profiles"


def profile_name_from_prefs(browser_prefs: Any, default: str = "Ops-Admin") -> str:
    """Read a profile name from common backend preference shapes."""
    if isinstance(browser_prefs, str):
        candidate = browser_prefs
    elif isinstance(browser_prefs, dict):
        candidate = (
            browser_prefs.get("profile_name")
            or browser_prefs.get("preferred_profile")
            or browser_prefs.get("profile")
            or browser_prefs.get("name")
            or default
        )
    else:
        candidate = default

    # A profile is a single directory below chrome_profiles. Never allow an API
    # response to escape that directory or create nested profile paths.
    candidate = re.sub(r"[^A-Za-z0-9._ -]", "_", str(candidate)).strip(" .")
    if candidate in {"", ".", ".."}:
        return default
    return candidate[:80]


@dataclass
class BrowserSession:
    playwright: Any
    context: BrowserContext
    page: Page
    profile_name: str

    async def close(self) -> None:
        await self.context.close()
        await self.playwright.stop()


async def launch_browser(
    profile_name: str = "Ops-Admin",
    *,
    headless: bool | None = None,
    profile_root: Path | None = None,
) -> BrowserSession:
    """Launch Chromium with a persistent profile directory."""
    safe_name = profile_name_from_prefs(profile_name)
    root = profile_root or PROFILE_ROOT
    user_data_dir = root / safe_name
    user_data_dir.mkdir(parents=True, exist_ok=True)
    if headless is None:
        headless = os.getenv("VENDORSYNC_HEADLESS", "0").lower() in {"1", "true", "yes"}

    playwright = await async_playwright().start()
    try:
        context = await playwright.chromium.launch_persistent_context(
            user_data_dir=str(user_data_dir),
            headless=headless,
            viewport={"width": 1440, "height": 1000},
            accept_downloads=True,
        )
    except Exception:
        await playwright.stop()
        raise
    page = context.pages[0] if context.pages else await context.new_page()
    return BrowserSession(playwright, context, page, safe_name)
