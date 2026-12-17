import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import {randomUUID} from "node:crypto";
import {scenarios, validate} from "./rules.mjs";

const root = path.resolve(import.meta.dirname, "..");
const ini = fs.readFileSync(process.env.VENDORSYNC_CONFIG || path.join(root, "services.ini"), "utf8");
const config = Object.fromEntries(ini.split(/\r?\n/).filter(s => s.includes("=")).map(s => s.split("=")));
const host = config.host, port = Number(config.website);
if (host !== "127.0.0.1" || !Number.isInteger(port) || !Number.isInteger(Number(config.backend)))
  throw Error("Invalid service contract");
const localIPs = new Set(["127.0.0.1", "::1", "::ffff:127.0.0.1", "::ffff:7f00:1", "localhost"]);
const authorities = new Set([...localIPs].map(ip => (ip.includes(":") ? "["+ip+"]" : ip)+":"+port));
const data = process.env.VENDORSYNC_DATA || path.join(root, "data");
fs.mkdirSync(data, {recursive: true});
const history = path.join(data, "test-submissions.jsonl");
const records = fs.existsSync(history) ? fs.readFileSync(history,"utf8").split("\n").filter(Boolean).map(row => JSON.parse(row)) : [];
const assets = new Map(["index.html","app.mjs","rules.mjs","style.css"].map(file =>
  ["/"+file,fs.readFileSync(path.join(import.meta.dirname,file))]));

async function submit(req, scenario) {
  const parts = [];
  let size = 0;
  for await (const chunk of req) {
    size += chunk.length;
    if (size > 21 * 1024 * 1024) throw Error("Request too large");
    parts.push(chunk);
  }
  const form = await new Response(Buffer.concat(parts), {headers: {"Content-Type":req.headers["content-type"]}}).formData();
  let message = validate(scenario, form);
  const files = [], fields = {};
  for (const [key,label,type] of scenarios[scenario].fields) {
    const value = form.get(key);
    if (type === "file") {
      if (value?.name) files.push(value.name);
      if (!message && await value.slice(0,5).text() !== "%PDF-") message = label + " must be a valid PDF.";
    } else {
      const text = String(value ?? "");
      if (text.length > 4096) message = label + " exceeds the length limit.";
      fields[key] = key === "bank_account_number" ? "••••" + text.slice(-4) : text.slice(0,4096);
    }
  }
  const record = {
    scenario, time:new Date().toISOString(), fields, files, message, passed:!message,
    code:message ? "" : "VND-" + scenario.slice(0,3).toUpperCase() + "-" + randomUUID().slice(0,8).toUpperCase()
  };
  fs.appendFileSync(history,JSON.stringify(record)+"\n");
  records.push(record);
  return record;
}

async function handle(req,res) {
  res.setHeader("Cache-Control","no-store");
  res.setHeader("X-Content-Type-Options","nosniff");
  res.setHeader("Content-Security-Policy","default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'");
  res.setHeader("Cross-Origin-Resource-Policy","same-origin");
  const send = (status,obj,type="application/json") => {
    res.writeHead(status,{"Content-Type":type+"; charset=utf-8"});
    res.end(type === "application/json" ? JSON.stringify(obj) : obj);
  };
  try {
    const authority = req.headers.host?.toLowerCase();
    if (!localIPs.has(req.socket.remoteAddress) || !authorities.has(authority) ||
        (req.headers.origin !== undefined && req.headers.origin.toLowerCase() !== "http://"+authority))
      return send(403,{error:"Loopback only"});
    const url = req.url.split("?")[0];
    if (req.method === "GET" && url === "/health") return send(200,{service:"vendorsync-test",status:"ok"});
    if (req.method === "GET" && url === "/favicon.ico") return send(204,"","image/x-icon");
    if (req.method === "GET" && ["/","/kyc","/procurement","/inspector"].includes(url))
      return send(200,assets.get("/index.html"),"text/html");
    if (req.method === "GET" && assets.has(url) && url !== "/index.html")
      return send(200,assets.get(url),url.endsWith(".css")?"text/css":"text/javascript");
    if (req.headers["x-vendorsync-site"] !== "local") return send(403,{error:"Use the local test site"});
    if (req.method === "GET" && url === "/state") {
      const response = await fetch("http://"+host+":"+Number(config.backend)+"/api/test-facts",{
        headers:{"X-VendorSync-Web":process.env.VENDORSYNC_WEB_TOKEN || ""},redirect:"error",signal:AbortSignal.timeout(3000)
      });
      if (!response.ok) throw Error("Backend unavailable");
      const {facts,mode} = await response.json();
      return send(200,{facts, mode, records:records.slice().reverse()});
    }
    if (req.method === "POST" && url === "/clear") {
      fs.writeFileSync(history,"");
      records.length = 0;
      return send(200,{cleared:true});
    }
    const match = /^\/submit\/(kyc|procurement)$/.exec(url);
    if (req.method === "POST" && match) return send(200,await submit(req,match[1]));
    send(404,{error:"Page not found"});
  } catch {
    send(400,{error:"Check the local service and the upload size."});
  }
}
http.createServer(handle).listen(port,host);
http.createServer(handle).on("error", error => {
  if (!["EAFNOSUPPORT","EADDRNOTAVAIL"].includes(error.code)) throw error;
}).listen({port,host:"::1",ipv6Only:true});

