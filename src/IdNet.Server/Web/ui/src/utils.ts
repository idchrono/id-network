// Pure helpers ported 1:1 from app.js for diffing against the vanilla source (plan step 2).
// relTime and the byte formatter moved to @idnet/ui `format` (plan #66 P1) — the SPA imports fmtBytes/relTime there.

// app.js:574-587 — release-upload helpers, values verbatim from the vanilla source. Spec #234 added the two server names:
// the same release train carries the server binaries, so the admin card uploads them like the client ones. Spec #380's
// follow-up adds the two OpenWrt names in the same lockstep — the router artifacts ride the same release train.
export const ARTIFACT_NAMES = ["idnet-client-linux-x64", "idnet-client-linux-arm64", "idnet-client-mac", "idnet-client-win.exe", "idnet-client-android.apk", "idnet-client-openwrt-arm64", "idnet-client-openwrt-x64", "idnet-server-linux-x64", "idnet-server-linux-arm64"]; // keep in lockstep with ReleasePublisher.ArtifactNames — anything else in the picked folder is skipped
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

// The server's embedded mesh node is a client record too, but it is not a device: its
// identity must never be rotated (#197) — its name is `server`, or the collision self-name `server-<8 hex>`. A broad
// `server-` prefix would swallow a user device like `server-room`, so the suffix form is exact (#189).
export const SERVER_NODE_NAME = "server";
export const SERVER_NODE_SUFFIX = /^server-[0-9a-f]{8}$/;
export const isEmbeddedServerNode = (name: string): boolean =>
  name === SERVER_NODE_NAME || SERVER_NODE_SUFFIX.test(name);
