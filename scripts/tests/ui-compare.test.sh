#!/usr/bin/env bash
# Test for scripts/ui-compare.mjs — the pure compare machinery behind the `--compare [ref]` mode of
# scripts/ui-visual-check.mjs / scripts/ui-visual-check-server.mjs (issue #567): the dependency-free
# PNG decode (all five filters), the pixel diff with tolerance, the capture-dir report and the CLI
# parsing. Hermetic like every harness here — no demo, no chrome, no network: a node driver encodes
# its own PNGs (including every filter type, so the decoder's unfilter path is exercised) and drives
# the module's exports.
#
#   bash scripts/tests/ui-compare.test.sh
#
# Prints PASS/FAIL per check; exits non-zero when any check fails. CI runs it (with every other
# harness) through scripts/tests/run-all.sh.

set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

cat > "$WORK/driver.mjs" <<'DRIVER'
// Drives scripts/ui-compare.mjs: <module-path> <workdir>
import { writeFileSync, mkdirSync } from "node:fs";
import { join } from "node:path";
import { pathToFileURL } from "node:url";
import { deflateSync } from "node:zlib";

const mod = await import(pathToFileURL(process.argv[2]).href);
const work = process.argv[3];

let fails = 0;
const check = (name, cond) => { console.log(`${cond ? "PASS" : "FAIL"} ${name}`); if (!cond) fails++; };
const throws = (fn) => { try { fn(); return false; } catch { return true; } };

// ---- minimal PNG encoder (8-bit, non-interlaced; the caller picks the per-row filter) ----------
const T = new Int32Array(256);
for (let n = 0; n < 256; n++) { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; T[n] = c; }
const crc32 = (buf) => { let c = -1; for (const b of buf) c = T[(c ^ b) & 0xff] ^ (c >>> 8); return (c ^ -1) >>> 0; };
const chunk = (type, data) => {
  const len = Buffer.alloc(4); len.writeUInt32BE(data.length);
  const t = Buffer.from(type, "ascii");
  const crc = Buffer.alloc(4); crc.writeUInt32BE(crc32(Buffer.concat([t, data])));
  return Buffer.concat([len, t, data, crc]);
};
const CHANNELS = { 0: 1, 2: 3, 4: 2, 6: 4 };
function pngEncode(width, height, colorType, pixels, filterForRow) {
  const channels = CHANNELS[colorType];
  const stride = width * channels;
  const raw = Buffer.alloc((stride + 1) * height);
  for (let y = 0; y < height; y++) {
    const f = filterForRow(y);
    raw[y * (stride + 1)] = f;
    for (let x = 0; x < stride; x++) {
      const v = pixels[y * stride + x];
      const left = x >= channels ? pixels[y * stride + x - channels] : 0;
      const up = y > 0 ? pixels[(y - 1) * stride + x] : 0;
      const upLeft = y > 0 && x >= channels ? pixels[(y - 1) * stride + x - channels] : 0;
      let enc = v;
      if (f === 1) enc = v - left;
      else if (f === 2) enc = v - up;
      else if (f === 3) enc = v - ((left + up) >> 1);
      else if (f === 4) {
        const p = left + up - upLeft;
        const pa = Math.abs(p - left), pb = Math.abs(p - up), pc = Math.abs(p - upLeft);
        enc = v - (pa <= pb && pa <= pc ? left : pb <= pc ? up : upLeft);
      }
      raw[y * (stride + 1) + 1 + x] = enc; // Buffer assignment wraps mod 256, as the PNG spec's arithmetic
    }
  }
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(width, 0); ihdr.writeUInt32BE(height, 4);
  ihdr[8] = 8; ihdr[9] = colorType;
  return Buffer.concat([
    Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]),
    chunk("IHDR", ihdr),
    chunk("IDAT", deflateSync(raw)),
    chunk("IEND", Buffer.alloc(0)),
  ]);
}

// ---- the fixture image: a deterministic RGBA pattern -------------------------------------------
const W = 9, H = 6;
const rgba = Buffer.alloc(W * H * 4);
for (let y = 0; y < H; y++) for (let x = 0; x < W; x++) {
  const i = (y * W + x) * 4;
  rgba[i] = (x * 29 + y * 7) & 0xff;
  rgba[i + 1] = (x * 13 + y * 53 + 11) & 0xff;
  rgba[i + 2] = (x * 71 + y * 3) & 0xff;
  rgba[i + 3] = 255;
}
const rgb = Buffer.from(rgba.filter((_, i) => i % 4 !== 3)); // colorType 2 drops the alpha channel
const gray = Buffer.from(rgba.filter((_, i) => i % 4 === 0)); // colorType 0 keeps one channel

// ---- decode: every filter type round-trips, every color type ------------------------------------
const none = (y) => 0;
const cycle = (y) => y % 5;
for (const [label, colorType, pixels, filter] of [
  ["RGBA filter 0", 6, rgba, none],
  ["RGBA filters cycling 0-4", 6, rgba, cycle],
  ["RGBA Paeth only", 6, rgba, (y) => 4],
  ["RGB filters cycling 0-4", 2, rgb, cycle],
  ["gray filters cycling 0-4", 0, gray, cycle],
]) {
  const img = mod.decodePng(pngEncode(W, H, colorType, pixels, filter));
  check(`${label}: dimensions and channels`, img.width === W && img.height === H && img.channels === CHANNELS[colorType]);
  check(`${label}: pixels round-trip`, Buffer.compare(img.data, pixels) === 0);
}
check("decode rejects a non-PNG", throws(() => mod.decodePng(Buffer.from("definitely not a png"))));

// ---- diff: tolerance, one-pixel delta, dimensions -----------------------------------------------
const a = mod.decodePng(pngEncode(W, H, 6, rgba, none));
const same = mod.decodePng(pngEncode(W, H, 6, rgba, cycle));
let d = mod.diffPng(a, same, 0);
check("identical images diff to identical", d.identical === true && d.differingPixels === 0 && d.maxDelta === 0);
const bumped = Buffer.from(rgba); bumped[(2 * W + 3) * 4] += 1; // one pixel's red channel, +1
const b = mod.decodePng(pngEncode(W, H, 6, bumped, none));
d = mod.diffPng(a, b, 0);
check("one bumped pixel differs at tolerance 0", d.identical === false && d.differingPixels === 1 && d.maxDelta === 1);
d = mod.diffPng(a, b, 1);
check("the same pixel passes at tolerance 1", d.identical === true);
const smaller = mod.decodePng(pngEncode(W - 1, H, 6, rgba.subarray(0, (W - 1) * H * 4), none));
d = mod.diffPng(a, smaller, 0);
check("dimension mismatch is reported, not compared", d.identical === false && d.reason === "dimensions");

// ---- dir compare: identical / differs / one-sided, and the names bound --------------------------
const cur = join(work, "current"), base = join(work, "baseline");
mkdirSync(cur, { recursive: true }); mkdirSync(base, { recursive: true });
const pngA = pngEncode(W, H, 6, rgba, none);
const pngB = pngEncode(W, H, 6, bumped, none);
writeFileSync(join(cur, "a.png"), pngA); writeFileSync(join(base, "a.png"), pngA);
writeFileSync(join(cur, "b.png"), pngA); writeFileSync(join(base, "b.png"), pngB);
writeFileSync(join(cur, "c.png"), pngA); // only in current — a new capture since the ref
writeFileSync(join(base, "stale.png"), pngA); // only in baseline — a stale file the names bound must ignore
let res = mod.compareCaptureDirs(cur, base, { names: ["a.png", "b.png", "c.png"], tolerance: 0 });
check("names bound: 3 compared, 2 differing", res.total === 3 && res.differing === 2 && res.identical === false);
check("stale baseline file ignored under a names bound", !res.files.some((f) => f.name === "stale.png"));
check("one-sided capture named only-current", res.files.some((f) => f.name === "c.png" && f.status === "only-current"));
res = mod.compareCaptureDirs(cur, base, { names: ["a.png"], tolerance: 0 });
check("single identical pair is no visible change", res.identical === true && res.differing === 0);
check("report says 'no visible change'", mod.formatCompareReport(res, "origin/develop").includes("no visible change: 1/1 captures identical to origin/develop"));
res = mod.compareCaptureDirs(cur, base, { names: ["b.png"], tolerance: 0 });
check("report says 'visible change'", mod.formatCompareReport(res, "origin/develop").includes("visible change: 1/1 captures differ from origin/develop"));

// ---- CLI parsing ----------------------------------------------------------------------------------
check("no flag is not compare mode", mod.parseCompareArg([]) === null);
check("--compare defaults to origin/develop", mod.parseCompareArg(["--compare"]).ref === "origin/develop");
check("--compare <ref> takes the next arg", mod.parseCompareArg(["--compare", "v2"]).ref === "v2");
check("--compare=<ref> parses inline", mod.parseCompareArg(["--compare=v2"]).ref === "v2");
check("--compare before a flag keeps the default", mod.parseCompareArg(["--compare", "--other"]).ref === "origin/develop");

console.log(fails === 0 ? "all ui-compare checks passed" : `${fails} ui-compare check(s) failed`);
process.exit(fails === 0 ? 0 : 1);
DRIVER

node "$WORK/driver.mjs" "$REPO_ROOT/scripts/ui-compare.mjs" "$WORK"
rc=$?
if [ "$rc" -ne 0 ]; then
  echo "FAILED: ui-compare harness"
  exit 1
fi
echo "ui-compare harness passed"