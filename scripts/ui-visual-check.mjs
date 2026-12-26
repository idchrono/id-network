#!/usr/bin/env node
// Plan #146 visual checklist: capture the four client views at desktop and phone widths from the demo
// server (Profiles retired with #351, DNS with #352). Requires Google Chrome and a running demo:
//   npm run dev:demo --workspace @idnet/client-ui -- --port 5201 --strictPort
//   node scripts/ui-visual-check.mjs
// Plan internet-filter #161 env knobs (deterministic per-state captures from an env-switched demo — the state itself
// comes from IDNET_UI_DEMO_FILTER / IDNET_UI_DEMO_PLATFORM of the RUNNING demo, this only picks what lands where):
//   UI_VIEWS=routing,connection   capture only these views (default: all four; "storage" navigates the sub-hash #/diagnostics/storage — spec #237 S3)
//   UI_SHOT_SUFFIX=filter-all     write <view>-<size>-filter-all.png instead of overwriting the default captures
// Issue #366: "routing-text" captures the Traffic rules panel in TEXT mode — the table|text pick persists per browser
// (localStorage), so the capture seeds the pick before the app boots; the hash stays #/routing.
// Issue #567 — a "no visible change" acceptance criterion is mechanically checkable across runs:
//   node scripts/ui-visual-check.mjs --compare [ref]     (default ref: origin/develop)
// serves the current tree's demo AND <ref>'s own demo (throwaway worktree + npm ci + dev:demo — both
// with the clock frozen, and served one at a time on ONE port since #602, so pages that render
// location.href show the same URL on both sides) and pixel-diffs the two capture sets: exit 0 = no
// visible change, exit 1 = visible change
// (per-capture report), exit 2 = mechanism error. UI_DEMO_URL is ignored in this mode (it serves its
// own demos); its captures stay under .tmp/ui-compare/<run>/. UI_COMPARE_TOLERANCE (0-255 per
// channel, default 0) relaxes the pixel delta; UI_SHOT_OUT redirects the capture dir (the compare
// mode uses it for its two passes). See scripts/ui-compare.mjs.
import { spawn } from "node:child_process";
import { mkdirSync, mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { parseCompareArg, runCompareMode } from "./ui-compare.mjs";

const base = process.env.UI_DEMO_URL || "http://localhost:5201";
const out = process.env.UI_SHOT_OUT || join(process.cwd(), ".tmp", "docs", "design", "146-control-center");
const views = (process.env.UI_VIEWS || "connection,routing,devices,diagnostics").split(",").map((v) => v.trim()).filter(Boolean);
// A view name may ride a sub-tab hash (spec #237 S3): "storage" captures Diagnostics → Storage at #/diagnostics/storage.
const VIEW_HASH = { storage: "diagnostics/storage", "routing-text": "routing" };
// A view may need state the URL alone cannot carry (issue #366): seeded before the app's scripts run.
const VIEW_INIT = { "routing-text": 'localStorage.setItem("idnet.client.rulesTextMode", "text")' };
const suffix = process.env.UI_SHOT_SUFFIX ? (process.env.UI_SHOT_SUFFIX.startsWith("-") ? process.env.UI_SHOT_SUFFIX : `-${process.env.UI_SHOT_SUFFIX}`) : "";
const sizes = [{ name: "1440", width: 1440, height: 1000 }, { name: "390", width: 390, height: 844 }];
mkdirSync(out, { recursive: true });

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function capture(view, size) {
  const port = 9300 + Math.floor(Math.random() * 500);
  const profile = mkdtempSync(join(tmpdir(), "cdp-"));
  const chrome = spawn("google-chrome", [
    "--headless", "--no-sandbox", "--disable-gpu", "--disable-dev-shm-usage", "--no-first-run",
    "--hide-scrollbars", `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`,
    `--window-size=${size.width},${size.height}`, "about:blank",
  ], { stdio: "ignore" });
  const getJson = async (path) => {
    for (let i = 0; i < 100; i++) {
      try { const r = await fetch(`http://127.0.0.1:${port}${path}`); if (r.ok) return await r.json(); } catch { /* not up */ }
      await sleep(100);
    }
    throw new Error("chrome did not start");
  };
  try {
    const version = await getJson("/json/version");
    const ws = new WebSocket(version.webSocketDebuggerUrl);
    await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
    let id = 0;
    const pending = new Map();
    ws.onmessage = (ev) => {
      const msg = JSON.parse(ev.data);
      if (msg.id && pending.has(msg.id)) {
        const { resolve, reject } = pending.get(msg.id);
        pending.delete(msg.id);
        msg.error ? reject(new Error(JSON.stringify(msg.error))) : resolve(msg.result);
      }
    };
    const send = (method, params = {}, sessionId) => new Promise((resolve, reject) => {
      const mid = ++id;
      pending.set(mid, { resolve, reject });
      ws.send(JSON.stringify({ id: mid, method, params, ...(sessionId ? { sessionId } : {}) }));
    });
    const { targetId } = await send("Target.createTarget", { url: "about:blank" });
    const { sessionId } = await send("Target.attachToTarget", { targetId, flatten: true });
    await send("Page.enable", {}, sessionId);
    await send("Runtime.enable", {}, sessionId);
    await send("Page.addScriptToEvaluateOnNewDocument", { source: 'document.documentElement.setAttribute("data-theme", "dark")' }, sessionId);
    if (VIEW_INIT[view]) await send("Page.addScriptToEvaluateOnNewDocument", { source: VIEW_INIT[view] }, sessionId);
    await send("Emulation.setDeviceMetricsOverride", { width: size.width, height: size.height, deviceScaleFactor: 1, mobile: size.width < 600 }, sessionId);
    await send("Page.navigate", { url: `${base}/?token=demo#/${VIEW_HASH[view] ?? view}` }, sessionId);
    await sleep(600);
    await send("Runtime.evaluate", { expression: 'document.documentElement.setAttribute("data-theme", "dark")' }, sessionId);
    await sleep(2900);
    const metrics = await send("Page.getLayoutMetrics", {}, sessionId);
    const content = metrics.cssContentSize;
    const shot = await send("Page.captureScreenshot", {
      format: "png",
      captureBeyondViewport: true,
      clip: { x: 0, y: 0, width: Math.ceil(content.width), height: Math.ceil(content.height), scale: 1 },
    }, sessionId);
    const file = join(out, `${view}-${size.name}${suffix}.png`);
    writeFileSync(file, Buffer.from(shot.data, "base64"));
    console.log(`${file} ${Math.ceil(content.width)}x${Math.ceil(content.height)}`);
    ws.close();
  } finally {
    chrome.kill("SIGKILL");
  }
}

// #567: `--compare [ref]` is self-contained — it serves the current tree's demo and <ref>'s own demo
// (throwaway worktree, both clocks frozen) itself, captures both and pixel-diffs them: exit 0 no
// visible change, 1 visible change, 2 mechanism error (see scripts/ui-compare.mjs). It runs BEFORE the
// normal pass below, which needs a demo already running at UI_DEMO_URL — the compare mode ignores that.
const compare = parseCompareArg(process.argv.slice(2));
if (compare) {
  process.exit(await runCompareMode({
    ref: compare.ref,
    workspace: "@idnet/client-ui",
    scriptPath: fileURLToPath(import.meta.url),
    tolerance: Number(process.env.UI_COMPARE_TOLERANCE || 0),
  }));
}

for (const size of sizes) for (const view of views) await capture(view, size);
console.log(`wrote ${views.length * sizes.length} captures to ${out}`);
