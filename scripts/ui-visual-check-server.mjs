#!/usr/bin/env node
// Plan #155 visual checklist: capture the server surfaces from the demo at desktop and phone widths.
//   npm run dev:demo --workspace @idnet/server-ui -- --port 5202 --strictPort
//   node scripts/ui-visual-check-server.mjs
// UI_DEMO_URL overrides the base URL (default http://localhost:5202), CHROME the browser binary.
// Issue #567 — a "no visible change" acceptance criterion is mechanically checkable across runs:
//   node scripts/ui-visual-check-server.mjs --compare [ref]     (default ref: origin/develop)
// serves the current tree's demo AND <ref>'s own demo (throwaway worktree + npm ci + dev:demo — both
// with the clock frozen, and served one at a time on ONE port since #602, so pages that render
// location.href — the server's join captures — show the same URL on both sides) and pixel-diffs the
// two capture sets: exit 0 = no visible change, exit 1 = visible change
// (per-capture report), exit 2 = mechanism error. UI_DEMO_URL is ignored in this mode (it serves its
// own demos); its captures stay under .tmp/ui-compare/<run>/. UI_COMPARE_TOLERANCE (0-255 per
// channel, default 0) relaxes the pixel delta; UI_SHOT_OUT redirects the capture dir (the compare
// mode uses it for its two passes). The env knobs below (UI_TABS, UI_SHOT_SUFFIX,
// UI_SERVER_UPDATE_CONFIRM) ride into both passes, so both sides capture the same set.
// See scripts/ui-compare.mjs.
import { spawn } from "node:child_process";
import { mkdirSync, mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { parseCompareArg, runCompareMode } from "./ui-compare.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const base = process.env.UI_DEMO_URL || "http://localhost:5202";
const out = process.env.UI_SHOT_OUT || join(here, "..", ".tmp", "docs", "design", "155-server-control-center");
const chrome = process.env.CHROME || "google-chrome";
mkdirSync(out, { recursive: true });

const SIZES = [{ name: "1440", width: 1440, height: 1000 }, { name: "390", width: 390, height: 844 }];
// Spec #237 S4 env knobs (deterministic per-state captures from an env-switched demo — the state comes from the
// IDNET_UI_DEMO_* of the RUNNING demo; this only picks what is captured and where it lands):
//   UI_TABS=maintenance    capture only these tab names — the device/public extras are skipped, so a second pass
//                          against an IDNET_UI_DEMO_TEMP=none demo shoots just the surface that state changes
//   UI_SHOT_SUFFIX=temp-none   write <tab>-<size>-temp-none.png instead of overwriting the default captures
const onlyTabs = process.env.UI_TABS ? process.env.UI_TABS.split(",").map((t) => t.trim()).filter(Boolean) : null;
const suffix = process.env.UI_SHOT_SUFFIX ? (process.env.UI_SHOT_SUFFIX.startsWith("-") ? process.env.UI_SHOT_SUFFIX : `-${process.env.UI_SHOT_SUFFIX}`) : "";
// Admin surfaces are tabs (store state, not routes): the capture clicks the nav button by its label.
const ALL_TABS = [
    ["overview", "Overview"],
    ["logs", "Logs"],
    ["access", "Access"],
    ["maintenance", "Maintenance"],
];
const TABS = onlyTabs ? ALL_TABS.filter(([name]) => onlyTabs.includes(name)) : ALL_TABS;
const PUBLIC = [
    ["gate", "/", false],
    ["join", "/join/demo-link-live", false],
    ["join-expired", "/join/demo-link-expired", false],
    ["join-unknown", "/join/demo-link-unknown", false],
];
// Spec #461: UI_SERVER_UPDATE_CONFIRM=1 (against an IDNET_UI_DEMO_SERVERUPDATE=available demo) also shoots the Server
// updates card's restart confirm — the dialog the Update press opens before anything is installed.
const serverUpdateConfirm = process.env.UI_SERVER_UPDATE_CONFIRM === "1";
const SERVER_UPDATE_CONFIRM = `(async () => {
    const btn = document.querySelector("#run-server-update");
    if (!btn) return false;
    btn.scrollIntoView();
    btn.click();
    await new Promise((r) => setTimeout(r, 500));
    return document.querySelector("#confirm-ok") !== null;
})()`;

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// #197: the Devices row's destructive regenerate — open the confirm on the first non-revoked row that offers it (the demo
// seeds joined rows), and the second variant presses #confirm-ok so the resulting "device added" card is captured too.
const ROTATE_OPEN = `(() => {
    for (const row of document.querySelectorAll("#clients tbody tr")) {
        const btn = [...row.querySelectorAll("button")].find((b) => b.textContent === "regenerate join link");
        if (btn) { btn.click(); return true; }
    }
    return false;
})()`;

const ROTATE_CONFIRM = `(async () => {
    let opened = false;
    for (const row of document.querySelectorAll("#clients tbody tr")) {
        const btn = [...row.querySelectorAll("button")].find((b) => b.textContent === "regenerate join link");
        if (btn) { btn.click(); opened = true; break; }
    }
    if (!opened) return false;
    await new Promise((r) => setTimeout(r, 500));
    const ok = document.querySelector("#confirm-ok");
    if (!ok) return false;
    ok.click();
    await new Promise((r) => setTimeout(r, 900));
    return true;
})()`;

// #457: the expired replacement card — shift the page clock past the demo's 15-minute link lifetime, then run the
// same row confirm; the card it lands on is born expired (the row pointer, no regenerate button).
const ROTATE_EXPIRED = `(() => { const real = Date.now; Date.now = () => real() + 16 * 60_000; })(), ${ROTATE_CONFIRM}`;

// plan server-admission-hardening #213: the devices table scrolls its actions horizontally at 1440 — scroll it to the
// end so the approve/revoke gateway buttons of every row (claim & approval states) sit inside the frame.
const GATEWAY_ACTIONS = `(async () => {
    // the pending-claim row's "approve gateway" action opens the security confirm — its copy IS the feature's
    // explanation, and the fixed overlay frames the row's badge behind it (the wrap's horizontal scroll does not
    // survive a full-page capture, so the confirm modal is the honest 1440 px surface for this control).
    for (const row of document.querySelectorAll("#clients tbody tr")) {
        const btn = [...row.querySelectorAll("button")].find((b) => b.textContent === "approve gateway");
        if (btn) { btn.click(); await new Promise((r) => setTimeout(r, 500)); return true; }
    }
    return false;
})()`;

async function capture(send, sessionId, { name, url, size, seed, tab, script, viewport = false }) {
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
    if (script) {
        // one interaction step (a click, or a click + the confirm) before the shot — awaited so the DOM settled first
        await send("Runtime.evaluate", { expression: script, awaitPromise: true }, sessionId);
        await sleep(800);
        // a focused modal can leave the page scrolled — the capture must start at the top (#197's phone shots).
        await send("Runtime.evaluate", { expression: "window.scrollTo(0, 0)" }, sessionId);
        await sleep(200);
    }
    const metrics = await send("Page.getLayoutMetrics", {}, sessionId);
    const css = metrics.cssContentSize ?? metrics.contentSize;
    // A dialog/card shot frames the VIEWPORT (a fixed overlay + a full-page clip misplaces the page behind it); the
    // surface shots stay full-page.
    const clip = viewport
        ? { x: 0, y: 0, width: size.width, height: size.height, scale: 1 }
        : { x: 0, y: 0, width: size.width, height: Math.ceil(css.height), scale: 1 };
    const shot = await send("Page.captureScreenshot", { format: "png", clip, captureBeyondViewport: !viewport }, sessionId);
    const file = join(out, `${name}-${size.name}${suffix}.png`);
    writeFileSync(file, Buffer.from(shot.data, "base64"));
    console.log(`${name}-${size.name}${suffix}.png  ${size.width}×${Math.ceil(css.height)}`);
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

// #567: `--compare [ref]` is self-contained — it serves the current tree's demo and <ref>'s own demo
// (throwaway worktree, both clocks frozen) itself, captures both and pixel-diffs them: exit 0 no
// visible change, 1 visible change, 2 mechanism error (see scripts/ui-compare.mjs). It runs BEFORE the
// normal pass below, which needs a demo already running at UI_DEMO_URL — the compare mode ignores that.
const compare = parseCompareArg(process.argv.slice(2));
if (compare) {
  process.exit(await runCompareMode({
    ref: compare.ref,
    workspace: "@idnet/server-ui",
    scriptPath: fileURLToPath(import.meta.url),
    tolerance: Number(process.env.UI_COMPARE_TOLERANCE || 0),
  }));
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
        if (serverUpdateConfirm) {
            await capture(send, sessionId, { name: "maintenance-server-update-confirm", url: `${base}/`, size, seed: true, tab: "Maintenance", script: SERVER_UPDATE_CONFIRM, viewport: true });
        }
        if (onlyTabs) continue; // a UI_TABS pass shoots only its tabs — the rotate/public extras describe the default demo state, not this pass
        // #197: the destructive replacement flow — the confirm, then the link card it lands on (demo route).
        await capture(send, sessionId, { name: "devices-rotate-confirm", url: `${base}/`, size, seed: true, tab: "Overview", script: ROTATE_OPEN, viewport: true });
        await capture(send, sessionId, { name: "devices-rotate-card", url: `${base}/`, size, seed: true, tab: "Overview", script: ROTATE_CONFIRM, viewport: true });
        // #457: the same card with the page clock past the demo's link lifetime — expired, no regenerate button.
        await capture(send, sessionId, { name: "devices-rotate-card-expired", url: `${base}/`, size, seed: true, tab: "Overview", script: ROTATE_EXPIRED, viewport: true });
        await capture(send, sessionId, { name: "devices-gateway-confirm", url: `${base}/`, size, seed: true, tab: "Overview", script: GATEWAY_ACTIONS, viewport: true });
        // public surfaces (no token; the gate needs the empty session)
        await send("Runtime.evaluate", { expression: 'try { localStorage.removeItem("idnet.token") } catch {}' }, sessionId);
        for (const [name, path] of PUBLIC) {
            await capture(send, sessionId, { name, url: `${base}${path}`, size, seed: false });
        }
    }
});

console.log(`wrote ${(TABS.length + (serverUpdateConfirm ? 1 : 0) + (onlyTabs ? 0 : PUBLIC.length + 4)) * SIZES.length} captures to ${out}`);
