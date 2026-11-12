#!/usr/bin/env node
// Plan #146 visual checklist: capture the six client views at desktop and phone widths from the demo
// server. Requires Google Chrome and a running demo:
//   npm run dev:demo --workspace @idnet/client-ui -- --port 5201 --strictPort
//   node scripts/ui-visual-check.mjs
import { spawn } from "node:child_process";
import { mkdirSync, mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

const base = process.env.UI_DEMO_URL || "http://localhost:5201";
const out = join(process.cwd(), "docs/design/146-control-center");
const views = ["connection", "profiles", "dns", "routing", "firewall", "diagnostics"];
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
    await send("Emulation.setDeviceMetricsOverride", { width: size.width, height: size.height, deviceScaleFactor: 1, mobile: size.width < 600 }, sessionId);
    await send("Page.navigate", { url: `${base}/?token=demo#/${view}` }, sessionId);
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
    const file = join(out, `${view}-${size.name}.png`);
    writeFileSync(file, Buffer.from(shot.data, "base64"));
    console.log(`${file} ${Math.ceil(content.width)}x${Math.ceil(content.height)}`);
    ws.close();
  } finally {
    chrome.kill("SIGKILL");
  }
}

for (const size of sizes) for (const view of views) await capture(view, size);
console.log(`wrote ${views.length * sizes.length} captures to ${out}`);
