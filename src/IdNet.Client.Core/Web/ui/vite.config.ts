/// <reference types="vitest/config" />
import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import { viteSingleFile } from "vite-plugin-singlefile";

// The client ships its web UI embedded in the binary (IdNet.Client.Web.static.*), and EmbeddedUi.Serve
// only serves FLAT paths — so the build must emit ONE self-contained index.html with JS+CSS inlined.
// outDir points at ../static: that directory IS the committed, embedded surface; emptyOutDir keeps it to
// exactly one file after every rebuild (the old vanilla files are removed from git by the swap commit).
export default defineConfig({
  plugins: [react(), viteSingleFile()],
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
