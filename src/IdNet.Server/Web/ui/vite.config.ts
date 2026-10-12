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
        build: {
            outDir: "../static",
            // Only the first build of the chain may wipe static, or it would delete its siblings.
            emptyOutDir: page === "index",
            rollupOptions: {
                input: fileURLToPath(new URL(`${page}.html`, import.meta.url)),
            },
        },
    };
});
