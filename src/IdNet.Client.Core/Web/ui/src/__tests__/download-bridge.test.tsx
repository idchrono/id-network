// Download bridge (spec #99): in native mode an export must stream its bytes to the shell over /__idnet/dl-*
// GETs — dl-open → dl-chunk×N → dl-commit(seq=N) — because this WebView silently drops <a download> on blob: URLs;
// everywhere else downloadBlob returns false without touching fetch and callers keep the anchor path. Proven
// through the exported entry point on realistic payloads: fetch sequence, byte-exact reassembly, non-native mode,
// mid-sequence failure (dl-abort, reject) and the empty-payload open→commit(seq=0) edge.
import { afterEach, describe, expect, it, vi } from "vitest";
import { downloadBlob } from "../transport";

const setNative = (on: boolean) => ((window as unknown as Record<string, unknown>).__IDNET_NATIVE__ = on ? true : undefined);

// jsdom's Blob has no arrayBuffer() — the same gap other tests dodge with FileReader (logs-page.test.tsx). Every real
// WebView browser has it, so polyfill it from FileReader here and let downloadBlob's `data.arrayBuffer()` run exactly
// as it does on the phone instead of faking the Blob away.
if (typeof Blob.prototype.arrayBuffer !== "function") {
  Blob.prototype.arrayBuffer = function (this: Blob): Promise<ArrayBuffer> {
    return new Promise((resolve, reject) => {
      const r = new FileReader();
      r.onload = () => resolve(r.result as ArrayBuffer);
      r.onerror = () => reject(r.error);
      r.readAsArrayBuffer(this);
    });
  };
}

/** jsdom stand-in for the shell's /__idnet interceptor: records every URL in call order and can fail one chunk —
 *  `rejectChunk` drops the request (WebView behaviour), `httpFailChunk` answers an error status. */
function stubBridge(opts: { rejectChunk?: number; httpFailChunk?: number } = {}) {
  const urls: string[] = [];
  const chunkSeq = (u: string) => (u.startsWith("/__idnet/dl-chunk?") ? Number(q(u, "seq")) : NaN);
  vi.stubGlobal(
    "fetch",
    vi.fn(async (url: string) => {
      const u = String(url);
      urls.push(u);
      const s = chunkSeq(u);
      if (s === opts.rejectChunk) throw new Error("net::ERR_WEBVIEW_DROP");
      if (s === opts.httpFailChunk) return { status: 500, ok: false, statusText: "Internal Server Error" };
      return { status: 200, ok: true, statusText: "OK" };
    }),
  );
  return urls;
}

const q = (u: string, k: string) => new URL(u, "http://native").searchParams.get(k)!;
const pathOf = (u: string) => u.split("?")[0];
const b64ToBytes = (b64: string) => Uint8Array.from(atob(b64), (c) => c.charCodeAt(0));

// ~100 KiB → 3 chunks of 49152 + 49152 + 1696 bytes; (i·131+7)&0xff hits every byte value (131 is coprime to 256),
// so base64's +/= alphabet and their %2B/%2F/%3D escapes all appear on the wire.
const payload = Uint8Array.from({ length: 100000 }, (_, i) => (i * 131 + 7) & 0xff);

afterEach(() => {
  setNative(false);
  vi.unstubAllGlobals();
});

describe("downloadBlob", () => {
  it("native: a ~100 KiB blob streams open→3 chunks→commit(seq=3), byte-exact, and resolves true", async () => {
    setNative(true);
    const urls = stubBridge();
    const name = "mesh log & report.txt"; // spaces + & must survive query-string encoding
    const mime = "application/gzip";

    const done = await downloadBlob(name, mime, new Blob([payload]));
    expect(done).toBe(true);

    expect(urls.map(pathOf)).toEqual(["/__idnet/dl-open", "/__idnet/dl-chunk", "/__idnet/dl-chunk", "/__idnet/dl-chunk", "/__idnet/dl-commit"]);
    expect(new Set(urls.map((u) => q(u, "id"))).size).toBe(1); // one session id on every leg

    expect(urls[0]).toContain("name=" + encodeURIComponent(name));
    expect(urls[0]).toContain("mime=" + encodeURIComponent(mime));
    expect(q(urls[0], "name")).toBe(name);
    expect(q(urls[0], "mime")).toBe(mime);

    const chunks = urls.filter((u) => pathOf(u) === "/__idnet/dl-chunk");
    expect(chunks.map((u) => q(u, "seq"))).toEqual(["0", "1", "2"]);
    const got = new Uint8Array(payload.length);
    let off = 0;
    for (const u of chunks) {
      const b = b64ToBytes(q(u, "b64"));
      got.set(b, off);
      off += b.length;
    }
    expect(off).toBe(payload.length);
    expect(got).toEqual(payload);

    expect(pathOf(urls[4])).toBe("/__idnet/dl-commit");
    expect(q(urls[4], "seq")).toBe("3");
  });

  it("native: an ArrayBuffer payload passes through as a single chunk, byte-exact", async () => {
    setNative(true);
    const urls = stubBridge();
    const buf = new ArrayBuffer(1234);
    new Uint8Array(buf).set(Uint8Array.from({ length: 1234 }, (_, i) => (i * 37) & 0xff));

    await expect(downloadBlob("peers.json", "application/json", buf)).resolves.toBe(true);
    expect(urls.map(pathOf)).toEqual(["/__idnet/dl-open", "/__idnet/dl-chunk", "/__idnet/dl-commit"]);
    expect(b64ToBytes(q(urls[1], "b64"))).toEqual(new Uint8Array(buf));
    expect(q(urls[2], "seq")).toBe("1");
  });

  it("native: an empty payload still runs open→commit with seq=0 (the native commit validates seq === received)", async () => {
    setNative(true);
    const urls = stubBridge();
    await expect(downloadBlob("empty.log.gz", "application/gzip", new Blob([]))).resolves.toBe(true);
    expect(urls.map(pathOf)).toEqual(["/__idnet/dl-open", "/__idnet/dl-commit"]);
    expect(q(urls[1], "seq")).toBe("0");
  });

  it("native: a chunk dropped mid-sequence fires dl-abort for that id and rejects", async () => {
    setNative(true);
    const urls = stubBridge({ rejectChunk: 1 });
    await expect(downloadBlob("big.log", "text/plain", new Blob([payload]))).rejects.toThrow("net::ERR_WEBVIEW_DROP");
    const id = q(urls[0], "id");
    expect(urls).toEqual([
      urls[0],
      expect.stringContaining("/__idnet/dl-chunk") as string,
      expect.stringContaining("/__idnet/dl-chunk") as string,
      `/__idnet/dl-abort?id=${id}`,
    ]);
    expect(urls.some((u) => pathOf(u) === "/__idnet/dl-commit")).toBe(false);
    expect(urls.some((u) => pathOf(u) === "/__idnet/dl-chunk" && q(u, "seq") === "2")).toBe(false);
  });

  it("native: an HTTP error on a chunk aborts the session and rejects", async () => {
    setNative(true);
    const urls = stubBridge({ httpFailChunk: 1 });
    await expect(downloadBlob("big.log", "text/plain", new Blob([payload]))).rejects.toThrow(/dl-chunk.*HTTP 500/);
    expect(urls[urls.length - 1]).toBe(`/__idnet/dl-abort?id=${q(urls[0], "id")}`);
  });

  it("non-native: resolves false with zero fetch calls (callers keep their <a download> anchor)", async () => {
    const urls = stubBridge();
    await expect(downloadBlob("report.txt", "text/plain", new Blob([payload]))).resolves.toBe(false);
    expect(urls).toEqual([]);
  });
});
