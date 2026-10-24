/// <reference types="vitest/config" />
import { fileURLToPath } from "node:url";
import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import { viteSingleFile } from "vite-plugin-singlefile";

// Three HTML entries (admin SPA, join page, downloads index) build into three self-contained files.
// One Vite invocation per page: vite-plugin-singlefile forces output.inlineDynamicImports=true, which
// rollup rejects with multiple inputs — the plan's step-1 MPA caveat confirmed empirically (build fails
// outright), so `npm run build` chains one single-input build per page over this shared config.
// outDir is ../static — the generated trio IS the embedded UI now (task 05 atomic swap); only the index build
// may empty it, so the chain's siblings survive and no stale vanilla files remain.
const PAGES = ["index", "join", "downloads"] as const;

export default defineConfig(({ mode }) => {
    const page: (typeof PAGES)[number] = (PAGES as readonly string[]).includes(mode) ? (mode as (typeof PAGES)[number]) : "index";
    return {
        plugins: [react(), viteSingleFile()],
        // @shared → src/IdNet.WebShared: TS sources shared with the client SPA (log-search-console Phase 0).
        // Must mirror tsconfig paths; vitest inherits this config, so tests resolve @shared through it too.
        // Purely a resolution alias — the three-page mode chain and singlefile output are undisturbed.
        resolve: {
            alias: {
                "@shared": fileURLToPath(new URL("../../../IdNet.WebShared", import.meta.url)),
            },
        },
        build: {
            outDir: "../static",
            // Only the first build of the chain may wipe static, or it would delete its siblings.
            emptyOutDir: page === "index",
            rollupOptions: {
                input: fileURLToPath(new URL(`${page}.html`, import.meta.url)),
            },
        },
        // `npm test` only — vite build ignores this block (mode is "test", which falls through to the index page config).
        // jsdom because App/store touch localStorage, EventSource and fetch; all three are stubbed in __tests__/fakeServer.ts.
        test: {
            environment: "jsdom",
            include: ["src/__tests__/**/*.test.ts?(x)"],
        },
    };
});
