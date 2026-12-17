import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

import { PORTAL_CONFIGS, renderIndexPage, renderPortalPage } from "./templates.js";

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const PUBLIC_DIR = path.join(__dirname, "public");
const ini = fs.readFileSync(process.env.VENDORSYNC_CONFIG || path.join(__dirname, "../services.ini"), "utf8");
const host = /^host=(.+)$/m.exec(ini)[1].trim();
if (host !== "127.0.0.1") throw Error("Expected loopback");
const PORT = Number(/^portals=(\d+)$/m.exec(ini)[1]);

const STATIC_ASSETS = new Map([
  ["/assets/styles.css", { file: path.join(PUBLIC_DIR, "styles.css"), contentType: "text/css; charset=utf-8" }],
  ["/assets/portal-validation.js", { file: path.join(PUBLIC_DIR, "portal-validation.js"), contentType: "application/javascript; charset=utf-8" }],
]);

const PORTAL_PAGES = new Map(
  Object.entries(PORTAL_CONFIGS).map(([route, config]) => [route, renderPortalPage(config)])
);
const INDEX_HTML = renderIndexPage();

function sendResponse(res, statusCode, contentType, body) {
  res.writeHead(statusCode, {
    "Content-Type": contentType,
    "Cache-Control": "no-store",
  });
  res.end(body);
}

const server = http.createServer((req, res) => {
  const url = new URL(req.url || "/", `http://${req.headers.host || host}`);
  const pathname = url.pathname.length > 1 ? url.pathname.replace(/\/+$/, "") : url.pathname;

  if (req.method !== "GET" && req.method !== "HEAD") {
    sendResponse(res, 405, "application/json; charset=utf-8", JSON.stringify({ error: "Method Not Allowed" }));
    return;
  }

  if (pathname === "/favicon.ico") {
    res.writeHead(204);
    res.end();
    return;
  }

  if (pathname === "/") {
    sendResponse(res, 200, "text/html; charset=utf-8", req.method === "HEAD" ? "" : INDEX_HTML);
    return;
  }

  if (pathname === "/health") {
    const payload = JSON.stringify({
      status: "ok",
      service: "vendorsync-portals",
      port: PORT,
      portals: ["/portal-1", "/portal-2", "/portal-3"],
    });
    sendResponse(res, 200, "application/json; charset=utf-8", req.method === "HEAD" ? "" : payload);
    return;
  }

  if (PORTAL_PAGES.has(pathname)) {
    const html = PORTAL_PAGES.get(pathname);
    sendResponse(res, 200, "text/html; charset=utf-8", req.method === "HEAD" ? "" : html);
    return;
  }

  if (STATIC_ASSETS.has(pathname)) {
    const asset = STATIC_ASSETS.get(pathname);
    const content = fs.readFileSync(asset.file, "utf8");
    sendResponse(res, 200, asset.contentType, req.method === "HEAD" ? "" : content);
    return;
  }

  sendResponse(res, 404, "application/json; charset=utf-8", JSON.stringify({ error: "Not Found", path: pathname }));
});

server.listen(PORT, host, () => {
  console.log(`VendorSync portals server listening on http://${host}:${PORT}`);
});
