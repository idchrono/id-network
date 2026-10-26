// `npm run dev:demo [-- <vite args>]` — runs this package's own Vite dev server with IDNET_UI_DEMO=1, which makes
// vite.config.ts load demo/plugin.ts (fixture-backed /api/*). An env var, not --mode: mode already selects the page here.
// Set in-process so it works the same in cmd, PowerShell and sh without a cross-env dependency.
process.env.IDNET_UI_DEMO = "1";
await import(new URL("../node_modules/vite/bin/vite.js", import.meta.url).href);
