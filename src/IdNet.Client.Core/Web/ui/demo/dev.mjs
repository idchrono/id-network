// `npm run dev:demo [-- <vite args>]` — runs this package's own Vite dev server with IDNET_UI_DEMO=1, which makes
// vite.config.ts load demo/plugin.ts (fixture-backed /api/*). Set in-process instead of in the npm script so it works the
// same in cmd, PowerShell and sh without a cross-env dependency; vite's CLI parses process.argv as if invoked directly.
process.env.IDNET_UI_DEMO = "1";
// vite's bin is not in its exports map, and workspace hoisting (plan #52 task 01) moved vite out of any
// ./node_modules near here — resolve the package via its exported package.json, then take bin/ beside it.
import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { pathToFileURL } from "node:url";
const viteBin = join(dirname(createRequire(import.meta.url).resolve("vite/package.json")), "bin", "vite.js");
await import(pathToFileURL(viteBin).href);
