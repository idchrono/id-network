/// <reference types="vitest/config" />
import { fileURLToPath } from "node:url";
import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import { viteSingleFile } from "vite-plugin-singlefile";

// `npm run dev:demo` (demo/dev.mjs) sets IDNET_UI_DEMO=1: only then is the fixture backend in demo/plugin.ts imported and
// added, so `npm run build` / `npm test` never load it. An env var, not --mode, so the gate works the same as the server SPA's.
const demo = process.env.IDNET_UI_DEMO === "1" ? [(await import("./demo/plugin")).default()] : [];

// The client ships its web UI embedded in the binary (IdNet.Client.Web.static.*), and EmbeddedUi.Serve
// only serves FLAT paths — so the build must emit ONE self-contained index.html with JS+CSS inlined.
// outDir points at ../static: that directory IS the committed, embedded surface; emptyOutDir keeps it to
// exactly one file after every rebuild (the old vanilla files are removed from git by the swap commit).
export default defineConfig({
  plugins: [react(), viteSingleFile(), ...demo],
  // @shared → src/IdNet.WebShared: TS sources shared with the server SPA (log-search-console Phase 0).
  // Must mirror tsconfig paths; vitest inherits this config, so tests resolve @shared through it too.
  resolve: {
    alias: {
      "@shared": fileURLToPath(new URL("../../../IdNet.WebShared", import.meta.url)),
    },
  },
  build: {
    outDir: "../static",
    emptyOutDir: true,
  },
  // `npm test` only — vite build ignores this block. jsdom because initStore reads location/localStorage.
  test: {
    environment: "jsdom",
    include: ["src/__tests__/**/*.test.ts?(x)"],
  },
});
