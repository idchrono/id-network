// Pure helpers ported 1:1 from app.js for diffing against the vanilla source (plan step 2).
// relTime and the byte formatter moved to @idnet/ui `format` (plan #66 P1) — the SPA imports fmtBytes/relTime there.

// The server's embedded mesh node is a client record too, but it is not a device: its
// identity must never be rotated (#197) — its name is `server`, or the collision self-name `server-<8 hex>`. A broad
// `server-` prefix would swallow a user device like `server-room`, so the suffix form is exact (#189).
export const SERVER_NODE_NAME = "server";
export const SERVER_NODE_SUFFIX = /^server-[0-9a-f]{8}$/;
export const isEmbeddedServerNode = (name: string): boolean =>
  name === SERVER_NODE_NAME || SERVER_NODE_SUFFIX.test(name);
