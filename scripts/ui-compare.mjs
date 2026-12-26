// Shared machinery for the `--compare [ref]` mode of scripts/ui-visual-check.mjs and
// scripts/ui-visual-check-server.mjs (issue #567): it makes a "no visible change" UI acceptance
// criterion mechanically checkable across runs. The mode regenerates the target ref's captures from
// that ref's OWN demo server — a throwaway git worktree of <ref> under `.tmp/ui-compare/`, `npm ci`'d
// and served by its own `npm run dev:demo` on an ephemeral port — and pixel-diffs them against the
// captures of the current tree. No committed binaries (the .tmp/ scratch rule stays intact) and no
// new dependencies: the PNG decode/diff is pure Node (node:zlib inflate + the five PNG filters).
//
// Both demos are the mode's OWN (the current tree's and the ref's, both frozen) and both carry a
// frozen clock, because the demo's live stats are a function of the seconds since the plugin started
// (`demo/fixtures.ts`: `statsFrame(t = floor((Date.now() - T0)/1000))` — the ping wobble, the rate
// sines, the uptime counter, the refused/forwarded counters, the `atUtc` stamps): two demo instances
// started minutes apart never render the same pixels, and a tolerance cannot bridge a whole digit.
// The freeze is a runtime preload (`--require` of a file the mode writes to its scratch run dir) —
// no repo file changes, the demo fixtures stay exactly as delivered. With the clock pinned to one
// instant every t-derived value is constant, the two sides differ only when the UI code differs, and
// both captures come from the same machine back to back, so font rendering and Chrome's PNG encoding
// cancel out. UI_COMPARE_TOLERANCE (0-255 per channel, default 0) remains for the brittle-across-
// machines case the issue anticipates.
//
// The two demos are also served ONE AT A TIME ON ONE PORT (#602): the server's public join page
// renders `location.href` (`join.tsx`: the URL block, the deep link and the copy text), port
// included, so two concurrent instances on two different ephemeral ports made the join captures
// differ on every compare pass — a UI-neutral tree could never exit 0. The mode serves the current
// tree's demo first (ephemeral port), captures it, stops it, then serves the ref's demo on that same
// port (`--strictPort`) and captures it: the rendered URL is byte-identical on both sides, and a
// genuine join-page change (copy text, layout) still fails the diff — nothing is masked.
//
// Exit codes of the mode:
//   0 — every compared capture is pixel-identical ("no visible change");
//   1 — a visible change (each differing capture named in the report);
//   2 — the mechanism itself failed (worktree/demo/capture error) — never a verdict about the UI.

import { execFileSync, spawn, spawnSync } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, readdirSync, writeFileSync } from "node:fs";
import { basename, join } from "node:path";
import { inflateSync } from "node:zlib";

export const DEFAULT_REF = "origin/develop";

// ---- CLI ---------------------------------------------------------------------------

// `--compare` (default ref), `--compare <ref>` or `--compare=<ref>`; null when absent.
export function parseCompareArg(argv, defaultRef = DEFAULT_REF) {
    for (let i = 0; i < argv.length; i++) {
        const arg = argv[i];
        if (arg === "--compare") {
            const next = argv[i + 1];
            if (next && !next.startsWith("-")) { i++; return { ref: next }; }
            return { ref: defaultRef };
        }
        if (arg.startsWith("--compare=")) {
            const ref = arg.slice("--compare=".length);
            return { ref: ref || defaultRef };
        }
    }
    return null;
}

// ---- PNG decode (8-bit, non-interlaced; color types 0 gray / 2 RGB / 4 gray+A / 6 RGBA) -------

const CHANNELS = { 0: 1, 2: 3, 4: 2, 6: 4 };

export function decodePng(buf) {
    const sig = [137, 80, 78, 71, 13, 10, 26, 10];
    for (let i = 0; i < 8; i++) if (buf[i] !== sig[i]) throw new Error("not a PNG");
    let pos = 8;
    let width = 0, height = 0, bitDepth = 0, colorType = 0, interlace = 0;
    const idat = [];
    while (pos + 8 <= buf.length) {
        const length = buf.readUInt32BE(pos);
        const type = buf.toString("ascii", pos + 4, pos + 8);
        const data = pos + 8;
        if (type === "IHDR") {
            width = buf.readUInt32BE(data);
            height = buf.readUInt32BE(data + 4);
            bitDepth = buf[data + 8];
            colorType = buf[data + 9];
            interlace = buf[data + 12];
        } else if (type === "IDAT") {
            idat.push(buf.subarray(data, data + length));
        } else if (type === "IEND") {
            break;
        }
        pos = data + length + 4; // past the CRC
    }
    if (!width || !height) throw new Error("PNG has no IHDR");
    if (bitDepth !== 8) throw new Error(`unsupported PNG bit depth ${bitDepth} (only 8 is)`);
    if (interlace !== 0) throw new Error("interlaced PNGs are not supported");
    const channels = CHANNELS[colorType];
    if (!channels) throw new Error(`unsupported PNG color type ${colorType}`);
    const raw = inflateSync(Buffer.concat(idat));
    const stride = width * channels;
    if (raw.length < (stride + 1) * height) throw new Error("PNG data is truncated");
    const out = Buffer.alloc(stride * height);
    let prev = null;
    for (let y = 0; y < height; y++) {
        const filter = raw[y * (stride + 1)];
        const from = y * (stride + 1) + 1;
        const row = out.subarray(y * stride, (y + 1) * stride);
        raw.copy(row, 0, from, from + stride); // the filtered bytes, unfiltered below in place
        for (let x = 0; x < stride; x++) {
            const left = x >= channels ? row[x - channels] : 0;
            const up = prev ? prev[x] : 0;
            let value = row[x];
            switch (filter) {
                case 0: break; // None
                case 1: value += left; break; // Sub
                case 2: value += up; break; // Up
                case 3: value += (left + up) >> 1; break; // Average
                case 4: { // Paeth
                    const upLeft = prev && x >= channels ? prev[x - channels] : 0;
                    const p = left + up - upLeft;
                    const pa = Math.abs(p - left), pb = Math.abs(p - up), pc = Math.abs(p - upLeft);
                    value += pa <= pb && pa <= pc ? left : pb <= pc ? up : upLeft;
                    break;
                }
                default: throw new Error(`unknown PNG filter ${filter}`);
            }
            row[x] = value; // Uint8Array assignment wraps mod 256, as the PNG spec's modular arithmetic
        }
        prev = row;
    }
    return { width, height, channels, data: out };
}

// ---- pixel diff ---------------------------------------------------------------------

export function diffPng(a, b, tolerance = 0) {
    if (a.width !== b.width || a.height !== b.height) {
        return { identical: false, reason: "dimensions", current: `${a.width}x${a.height}`, baseline: `${b.width}x${b.height}` };
    }
    if (a.channels !== b.channels) {
        return { identical: false, reason: "channels", current: `${a.channels}-channel`, baseline: `${b.channels}-channel` };
    }
    const total = a.width * a.height;
    let differing = 0;
    let maxDelta = 0;
    for (let i = 0; i < a.data.length; i += a.channels) {
        let diff = false;
        for (let c = 0; c < a.channels; c++) {
            const d = Math.abs(a.data[i + c] - b.data[i + c]);
            if (d > maxDelta) maxDelta = d;
            if (d > tolerance) diff = true;
        }
        if (diff) differing++;
    }
    return { identical: differing === 0, differingPixels: differing, totalPixels: total, percent: total ? (100 * differing) / total : 0, maxDelta };
}

// ---- directory compare ----------------------------------------------------------------

// Compares the capture dirs by name. `names` (the captures the current pass just wrote) bounds the
// comparison so stale files from earlier runs in the scratch dir cannot read as a change; without
// it, every PNG present in either dir is compared.
export function compareCaptureDirs(currentDir, baselineDir, { names, tolerance = 0 } = {}) {
    const list = names
        ? [...names].sort()
        : [...new Set([...readdirSync(currentDir), ...readdirSync(baselineDir)])].filter((n) => n.endsWith(".png")).sort();
    const files = [];
    for (const name of list) {
        const current = join(currentDir, name);
        const baseline = join(baselineDir, name);
        if (!existsSync(current)) { files.push({ name, status: "only-baseline" }); continue; }
        if (!existsSync(baseline)) { files.push({ name, status: "only-current" }); continue; }
        try {
            const diff = diffPng(decodePng(readFileSync(current)), decodePng(readFileSync(baseline)), tolerance);
            files.push(diff.identical ? { name, status: "identical" } : { name, status: "differs", ...diff });
        } catch (err) {
            files.push({ name, status: "error", error: err.message || String(err) });
        }
    }
    const differing = files.filter((f) => f.status !== "identical");
    return { identical: differing.length === 0, files, total: files.length, differing: differing.length };
}

export function formatCompareReport(result, ref, { tolerance = 0 } = {}) {
    const lines = [`compare vs ${ref}${tolerance ? ` (per-channel tolerance ${tolerance})` : ""}:`];
    for (const f of result.files) {
        if (f.status === "identical") lines.push(`  ${f.name}  identical`);
        else if (f.status === "differs" && f.reason === "dimensions") lines.push(`  ${f.name}  DIFFERS dimensions ${f.current} (current) vs ${f.baseline} (ref)`);
        else if (f.status === "differs") lines.push(`  ${f.name}  DIFFERS ${f.differingPixels}/${f.totalPixels} px (${f.percent.toFixed(2)}%), maxDelta ${f.maxDelta}`);
        else if (f.status === "only-current") lines.push(`  ${f.name}  DIFFERS new capture — absent from ${ref}`);
        else if (f.status === "only-baseline") lines.push(`  ${f.name}  DIFFERS capture removed since ${ref}`);
        else lines.push(`  ${f.name}  ERROR ${f.error}`);
    }
    lines.push(result.identical
        ? `no visible change: ${result.total}/${result.total} captures identical to ${ref}`
        : `visible change: ${result.differing}/${result.total} captures differ from ${ref}`);
    return lines.join("\n");
}

// ---- the compare mode itself ----------------------------------------------------------

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const slug = (ref) => ref.replace(/[^a-z0-9]+/gi, "-").replace(/^-+|-+$/g, "") || "ref";
const tail = (s, n = 30) => String(s || "").trim().split("\n").slice(-n).join("\n");

function git(cwd, args) {
    const r = spawnSync("git", args, { cwd, encoding: "utf8" });
    if (r.status !== 0) throw new Error(`git ${args.join(" ")}: ${tail(r.stderr || r.stdout)}`);
    return r.stdout;
}

// The clock freeze every demo of a compare pass carries: `Date` resolves to one fixed instant, so
// every t-derived fixture value (the stats wobble, uptime, counters, `atUtc` stamps, the `ago()`
// rows) is constant for the life of the process and identical across the two demos. Explicit dates
// keep working (RealDate handles them); `instanceof Date` and the prototype methods are intact.
const FREEZE_CLOCK = `// Written by scripts/ui-compare.mjs (#567) — the demo server's clock, pinned to one instant.
const FIXED = Date.parse("2026-01-01T00:00:00.000Z");
const RealDate = Date;
const FrozenDate = function FrozenDate(...args) {
    if (args.length === 0) return new RealDate(FIXED);
    return args.length === 1 ? new RealDate(args[0]) : new RealDate(...args);
};
FrozenDate.prototype = RealDate.prototype;
Object.setPrototypeOf(FrozenDate, RealDate);
FrozenDate.now = () => FIXED;
FrozenDate.parse = RealDate.parse.bind(RealDate);
FrozenDate.UTC = RealDate.UTC.bind(RealDate);
globalThis.Date = FrozenDate;
`;

// Starts <workspace>'s demo server from `cwd` with the clock frozen, and resolves once it answers.
// Without `port` it binds an OS-assigned ephemeral port; with `port` it binds exactly that port
// (`--strictPort` — the mode reuses one port for both demos in turn, #602, and a silent rebind would
// put the two sides' `location.href`s back on different ports). The demo's env switches
// (IDNET_UI_DEMO_*) ride the parent's env, so a state knob applies to both sides of a compare pass
// alike. The server runs in its own process group (`detached`), so stop() can kill npm AND its vite
// grandchild — killing only the npm wrapper orphans the server, which then holds the port.
async function startDemo({ cwd, workspace, preload, port }) {
    const portArgs = port ? ["--port", String(port), "--strictPort"] : ["--port", "0"];
    const proc = spawn("npm", ["run", "dev:demo", "--workspace", workspace, "--", ...portArgs], {
        cwd,
        env: { ...process.env, NODE_OPTIONS: `--require ${preload}` },
        stdio: ["ignore", "pipe", "pipe"],
        detached: true,
    });
    let out = "";
    let err = "";
    proc.stdout.on("data", (d) => { out += d; });
    proc.stderr.on("data", (d) => { err += d; });
    const alive = () => {
        if (proc.exitCode !== null || proc.signalCode !== null) {
            throw new Error(`the ${workspace} demo server exited early (code ${proc.exitCode}):\n${tail(out)}\n${tail(err)}`);
        }
    };
    // vite prints the bound port (its Local: line) — with --port 0 that is the OS-assigned one.
    let base = null;
    const portDeadline = Date.now() + 90_000;
    while (!base && Date.now() < portDeadline) {
        alive();
        const m = out.match(/localhost:(\d+)/);
        if (m) base = `http://localhost:${m[1]}`;
        else await sleep(250);
    }
    if (!base) throw new Error(`the ${workspace} demo did not print its port within 90 s:\n${tail(out)}\n${tail(err)}`);
    const readyDeadline = Date.now() + 120_000;
    for (;;) {
        alive();
        try {
            const r = await fetch(`${base}/`);
            if (r.ok) break;
        } catch { /* not answering yet */ }
        if (Date.now() > readyDeadline) throw new Error(`the ${workspace} demo at ${base} did not answer within 120 s:\n${tail(out)}\n${tail(err)}`);
        await sleep(500);
    }
    return { base, stop: () => { try { process.kill(-proc.pid, "SIGKILL"); } catch { /* already gone */ } } };
}

// Runs the whole compare pass: current tree's demo vs <ref>'s demo (throwaway worktree), both frozen,
// both captured through this script re-invoked without --compare (UI_SHOT_OUT redirects each pass).
// Returns the mode's exit code (0/1/2). `tolerance` relaxes the per-channel pixel delta (default 0).
export async function runCompareMode({ ref, workspace, scriptPath, tolerance = 0, log = console }) {
    let repoRoot;
    try {
        repoRoot = execFileSync("git", ["rev-parse", "--show-toplevel"], { encoding: "utf8" }).trim();
    } catch (err) {
        log.error(`compare mode failed: cannot resolve the repository root: ${err.message}`);
        return 2;
    }
    if (!existsSync(join(repoRoot, "node_modules"))) {
        log.error(`compare mode failed: ${repoRoot}/node_modules is missing — run \`npm ci\` at the repo root first (the current tree's demo is served from it).`);
        return 2;
    }
    const runDir = join(repoRoot, ".tmp", "ui-compare", `${slug(ref)}-${Date.now()}-${process.pid}`);
    const worktree = join(runDir, "worktree");
    const currentCaptures = join(runDir, "captures-current");
    const refCaptures = join(runDir, "captures-ref");
    const preload = join(runDir, "freeze-clock.cjs");
    mkdirSync(runDir, { recursive: true });
    writeFileSync(preload, FREEZE_CLOCK);
    const demos = [];
    try {
        git(repoRoot, ["worktree", "add", "--detach", worktree, ref]);
        const ci = spawnSync("npm", ["ci", "--prefer-offline", "--no-audit", "--no-fund"], {
            cwd: worktree, stdio: "pipe", encoding: "utf8", timeout: 600_000,
        });
        if (ci.status !== 0) throw new Error(`npm ci in the ${ref} worktree failed:\n${tail(ci.stdout)}\n${tail(ci.stderr)}`);
        const capturePass = (demoBase, outDir) => {
            const child = spawnSync(process.execPath, [scriptPath], {
                cwd: repoRoot,
                env: { ...process.env, UI_DEMO_URL: demoBase, UI_SHOT_OUT: outDir },
                stdio: "inherit",
            });
            if (child.status !== 0) throw new Error(`the capture pass against ${demoBase} failed (exit ${child.status ?? `signal ${child.signalCode}`})`);
        };
        // #602: the two demos are served ONE AT A TIME ON ONE PORT — the server's join page renders
        // `location.href`, port included, so two concurrent instances on two ephemeral ports made the
        // join captures differ on every pass. The current tree's demo binds an ephemeral port, is
        // captured, then stops; the ref's demo takes that same port (`--strictPort`) and is captured.
        let demo = await startDemo({ cwd: repoRoot, workspace, preload });
        demos.push(demo);
        capturePass(demo.base, currentCaptures);
        const port = new URL(demo.base).port;
        demo.stop();
        demo = await startDemo({ cwd: worktree, workspace, preload, port });
        demos.push(demo);
        capturePass(demo.base, refCaptures);
    } catch (err) {
        log.error(`compare mode failed: ${err.message}`);
        return 2;
    } finally {
        for (const demo of demos) demo.stop();
        spawnSync("git", ["worktree", "remove", "--force", worktree], { cwd: repoRoot, stdio: "ignore" });
        spawnSync("git", ["worktree", "prune"], { cwd: repoRoot, stdio: "ignore" });
    }
    // Both capture dirs are fresh (one run dir per pass), so every PNG in them belongs to this pass —
    // no names bound needed; stale scratch files cannot read as a change.
    const result = compareCaptureDirs(currentCaptures, refCaptures, { tolerance });
    // An empty comparison is not a verdict (a UI_VIEWS=/UI_TABS= typo would otherwise read as
    // "no visible change: 0/0"), and neither is an undecodable capture — both are mechanism errors.
    if (result.total === 0) {
        log.error("compare mode failed: the capture passes wrote no captures — check UI_VIEWS / UI_TABS");
        return 2;
    }
    log.log(formatCompareReport(result, ref, { tolerance }));
    if (result.files.some((f) => f.status === "error")) {
        log.error("compare mode failed: a capture could not be decoded — a mechanism error, not a UI verdict");
        return 2;
    }
    log.log(`captures kept for inspection: ${currentCaptures} (current) and ${refCaptures} (${ref})`);
    return result.identical ? 0 : 1;
}