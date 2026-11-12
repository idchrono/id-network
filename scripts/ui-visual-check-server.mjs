#!/usr/bin/env node
// Plan #155 visual checklist: capture the server surfaces from the demo at desktop and phone widths.
//   npm run dev:demo --workspace @idnet/server-ui -- --port 5202 --strictPort
//   node scripts/ui-visual-check-server.mjs
// UI_DEMO_URL overrides the base URL (default http://localhost:5202), CHROME the browser binary.
import { spawn } from "node:child_process";
import { mkdirSync, mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const base = process.env.UI_DEMO_URL || "http://localhost:5202";
const out = join(here, "..", ".tmp", "docs", "design", "155-server-control-center");
const chrome = process.env.CHROME || "google-chrome";
mkdirSync(out, { recursive: true });

const SIZES = [{ name: "1440", width: 1440, height: 1000 }, { name: "390", width: 390, height: 844 }];
// Admin surfaces are tabs (store state, not routes): the capture clicks the nav button by its label.
const TABS = [
    ["overview", "Overview"],
    ["logs", "Logs"],
    ["access", "Access"],
    ["maintenance", "Maintenance"],
];
const PUBLIC = [
    ["gate", "/", false],
    ["join", "/join/demo-link-live", false],
    ["join-expired", "/join/demo-link-expired", false],
    ["join-unknown", "/join/demo-link-unknown", false],
    ["downloads", "/downloads/", false],
];

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function capture(send, sessionId, { name, url, size, seed, tab }) {
    await send("Emulation.setDeviceMetricsOverride", { width: size.width, height: size.height, deviceScaleFactor: 1, mobile: size.width < 600 }, sessionId);
    await send("Page.navigate", { url }, sessionId);
    await sleep(1200);
    await send("Runtime.evaluate", { expression: 'document.documentElement.setAttribute("data-theme","dark")' }, sessionId);
    if (seed) {
        // the server SPA has no ?token= boot path (the client does): seed the stored admin token like a signed-in admin
        await send("Runtime.evaluate", { expression: 'try { localStorage.setItem("idnet.token", "demo") } catch {}' }, sessionId);
        await send("Page.reload", {}, sessionId);
        await sleep(1500);
        await send("Runtime.evaluate", { expression: 'document.documentElement.setAttribute("data-theme","dark")' }, sessionId);
    }
    if (tab) {
        await send("Runtime.evaluate", { expression: `[...document.querySelectorAll("nav.tab-bar button")].find((b) => b.textContent === ${JSON.stringify(tab)})?.click()` }, sessionId);
        await sleep(1200);
    }
    const metrics = await send("Page.getLayoutMetrics", {}, sessionId);
    const css = metrics.cssContentSize ?? metrics.contentSize;
    const shot = await send("Page.captureScreenshot", { format: "png", clip: { x: 0, y: 0, width: size.width, height: Math.ceil(css.height), scale: 1 }, captureBeyondViewport: true }, sessionId);
    const file = join(out, `${name}-${size.name}.png`);
    writeFileSync(file, Buffer.from(shot.data, "base64"));
    console.log(`${name}-${size.name}.png  ${size.width}×${Math.ceil(css.height)}`);
}

async function withChrome(fn) {
    const port = 9600 + Math.floor(Math.random() * 300);
    const profile = mkdtempSync(join(tmpdir(), "cdp-155-"));
    const proc = spawn(chrome, [
        "--headless", "--no-sandbox", "--disable-gpu", "--disable-dev-shm-usage", "--no-first-run",
        "--hide-scrollbars", `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`, "about:blank",
    ], { stdio: "ignore" });
    const getJson = async (path) => {
        for (let i = 0; i < 100; i++) {
            try { const r = await fetch(`http://127.0.0.1:${port}${path}`); if (r.ok) return await r.json(); } catch { /* not up yet */ }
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
        await fn(send);
    } finally {
        proc.kill("SIGKILL");
    }
}

await withChrome(async (send) => {
    const { targetId } = await send("Target.createTarget", { url: "about:blank" });
    const { sessionId } = await send("Target.attachToTarget", { targetId, flatten: true });
    await send("Page.enable", {}, sessionId);
    await send("Runtime.enable", {}, sessionId);

    for (const size of SIZES) {
        // seeded admin session → the four tabs
        for (const [name, tab] of TABS) {
            await capture(send, sessionId, { name, url: `${base}/`, size, seed: true, tab });
        }
        // public surfaces (no token; the gate needs the empty session)
        await send("Runtime.evaluate", { expression: 'try { localStorage.removeItem("idnet.token") } catch {}' }, sessionId);
        for (const [name, path] of PUBLIC) {
            await capture(send, sessionId, { name, url: `${base}${path}`, size, seed: false });
        }
    }
});

console.log(`wrote ${(TABS.length + PUBLIC.length) * SIZES.length} captures to ${out}`);
