"""Fast, screenshot-free form inspection through the page DOM."""

from __future__ import annotations

from typing import Any

from playwright.async_api import Page


SCRAPE_SCRIPT = r"""() => {
  const candidates = Array.from(document.querySelectorAll('input, select, textarea'));
  const explicitLabels = new Map();
  document.querySelectorAll('label[for]').forEach((label) => {
    if (!explicitLabels.has(label.htmlFor)) explicitLabels.set(label.htmlFor, label);
  });
  const isVisible = (el) => {
    if (el.type === 'hidden') return false;
    const style = getComputedStyle(el);
    return style.display !== 'none' && style.visibility !== 'hidden' &&
      el.getClientRects().length > 0;
  };
  const visible = candidates.filter(isVisible);
  return visible.map((el, index) => {
    let label = '';
    if (el.id) {
      const explicit = explicitLabels.get(el.id);
      if (explicit) label = (explicit.innerText || explicit.textContent || '').trim();
    }
    if (!label) {
      const wrapping = el.closest('label');
      if (wrapping) {
        const clone = wrapping.cloneNode(true);
        clone.querySelectorAll('input, select, textarea').forEach((node) => node.remove());
        label = (clone.innerText || clone.textContent || '').trim();
      }
    }
    label = (label || '').trim();
    if (!label) label = (el.getAttribute('aria-label') || '').trim();
    if (!label) label = (el.getAttribute('placeholder') || '').trim();
    const selectorToken = `vs-${index}`;
    el.setAttribute('data-vendorsync-target', selectorToken);
    return {
      id: el.id || '',
      name: el.getAttribute('name') || '',
      label,
      type: el.tagName.toLowerCase() === 'select' ? 'select' :
        (el.tagName.toLowerCase() === 'textarea' ? 'textarea' : (el.type || 'text')),
      required: Boolean(el.required || el.getAttribute('aria-required') === 'true'),
      selector: `[data-vendorsync-target="${selectorToken}"]`
    };
  });
}"""


async def scrape_form_fields(page: Page) -> list[dict[str, Any]]:
    """Return visible form controls as plain JSON-compatible dictionaries."""
    return await page.evaluate(SCRAPE_SCRIPT)


async def inspect_portal(page: Page, url: str) -> tuple[list[dict[str, Any]], float]:
    """Navigate, then time only the DOM extraction work (milliseconds)."""
    await page.goto(url, wait_until="domcontentloaded")
    await page.wait_for_load_state("domcontentloaded")
    import time

    started = time.perf_counter()
    fields = await scrape_form_fields(page)
    elapsed_ms = (time.perf_counter() - started) * 1000
    return fields, elapsed_ms
