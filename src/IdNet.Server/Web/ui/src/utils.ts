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
