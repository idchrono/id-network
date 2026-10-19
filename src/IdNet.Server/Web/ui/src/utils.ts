// Pure helpers ported 1:1 from app.js for diffing against the vanilla source (plan step 2).

export function relTime(iso?: string | null): string {
    if (!iso) return "—";
    const s = Math.max(0, (Date.now() - Date.parse(iso)) / 1000);
    if (s < 5) return "just now";
    if (s < 60) return Math.floor(s) + "s ago";
    if (s < 3600) return Math.floor(s / 60) + "m ago";
    if (s < 86400) return Math.floor(s / 3600) + "h ago";
    return new Date(iso).toLocaleDateString();
}

export function formatBytes(b: number | null | undefined): string {
    if (b == null || b === 0) return "—";
    if (b < 1024) return b + " B";
    if (b < 1024 * 1024) return (b / 1024).toFixed(1) + " KB";
    if (b < 1024 * 1024 * 1024) return (b / (1024 * 1024)).toFixed(1) + " MB";
    return (b / (1024 * 1024 * 1024)).toFixed(2) + " GB";
}

// app.js:574-587 — release-upload helpers, values verbatim from the vanilla source.
export const ARTIFACT_NAMES = ["idnet-client-linux-x64", "idnet-client-linux-arm64", "idnet-client-mac", "idnet-client-win.exe", "idnet-android.apk"]; // keep in lockstep with ReleasePublisher.ArtifactNames — anything else in the picked folder is skipped
export const RELEASE_STAMP = /^\d{4}\.\d{2}\.\d{2}\.\d{6}$/; // date +%Y.%m.%d.%H%M%S — the shape the server's IsReleaseStamp demands

// ---- logs modal helpers (plan file-logging-incident-analysis task 06) ----------------------------------------
// datetime-local fields hold UTC wall-clock time at second precision; the endpoint takes naive values as UTC and we
// make that explicit with a trailing Z on send. The client's incident copy block (task 05) leads with two labeled
// lines — `from=<ISO>` / `to=<ISO>`, then a blank line and every window line — which is exactly what these parse.

const PASTE_WINDOW = /^\s*from=(\S+)[ \t]*\r?\n[ \t]*to=(\S+)/; // the copy block's first two lines, in order
const SINGLE_TS = /^\s*(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)\s*$/; // one bare instant

// UTC ISO (any form new Date accepts) → datetime-local field value at second precision; null when unparseable.
export function isoToField(iso: string): string | null {
    const ms = Date.parse(iso);
    return Number.isNaN(ms) ? null : new Date(ms).toISOString().slice(0, 19);
}

// Paste-box contract (documented in the modal's placeholder): a `from=`/`to=` copy block fills both fields exactly;
// a single timestamp falls back to ±30 minutes around it. Anything else → null ("not recognized yet").
export function parseLogPaste(text: string): { from: string; to: string } | null {
    const block = PASTE_WINDOW.exec(text);
    if (block) {
        const from = isoToField(block[1]);
        const to = isoToField(block[2]);
        return from && to ? { from, to } : null; // labeled lines present but garbage → not a usable window
    }
    const single = SINGLE_TS.exec(text);
    if (!single) return null;
    const ms = Date.parse(single[1]);
    if (Number.isNaN(ms)) return null;
    const half = 30 * 60_000; // ±30 min default around a lone timestamp — the documented fallback window
    return { from: new Date(ms - half).toISOString().slice(0, 19), to: new Date(ms + half).toISOString().slice(0, 19) };
}

// Query string for GET /api/logs (task-04 contract): empty fields are omitted entirely — no params means the
// endpoint's own default view (newest ~500 ring+today lines), and "all" is UI-only: `level` there is a FLOOR, so it
// ships only when one was picked. Field values never carry an offset; Z states the UTC reading explicitly. Zero-fractional
// padding ("…T12:33:05.00", which jsdom's datetime-local getter appends) carries no information and is stripped first —
// a real browser at step=1 sends second precision anyway, so this only normalizes an environment artifact.
export function logsQuery(from: string, to: string, level: string, q: string): string {
    const p = new URLSearchParams();
    if (from) p.set("from", from.replace(/\.0+$/, "") + "Z");
    if (to) p.set("to", to.replace(/\.0+$/, "") + "Z");
    if (level && level !== "all") p.set("level", level);
    if (q) p.set("q", q);
    const s = p.toString();
    return "/api/logs" + (s ? "?" + s : "");
}

// The staged folder is either <picked>/release-<stamp>/… (a flat staging dir with its artifacts, manifest.json,
// .stamped) or <picked>/<stamp>/… + <picked>/manifest.json (a publish dir); detect the stamp from the picked
// folder name or the first subdir. The picked folder itself is segments[0] of every webkitRelativePath.
export function detectReleaseStamp(segments: string[]): string | null {
    const folder = segments[0];
    if (RELEASE_STAMP.test(folder)) return folder;
    const flat = /^release-(\d{4}\.\d{2}\.\d{2}\.\d{6})$/.exec(folder);
    if (flat) return flat[1];
    if (RELEASE_STAMP.test(segments[1] || "")) return segments[1];
    return null;
}
