---
type: task
status: completed
created: 2026-10-08
---

# Client Web UI → React (single-file build, committed dist)

## Status: Completed (2026-10-08 — f41c5fb sources, 352b099 atomic swap + scripts/ui-build.sh)

Verified: rebuild byte-deterministic (md5 `a80a51de…`); `Web/static` holds exactly the one generated `index.html`; zero C#/csproj diff; `dotnet build` and the full `scripts/build.sh` (linux/mac/win/server/android) succeed with no Node in the dotnet path; the published `artifacts/idnet-client-linux` serves the committed bundle byte-identically (embed path proven). UI smoke-tested in a browser against a running client (port 18788, isolated config): token gate incl. wrong-token "unauthorized" + localStorage auto-login + `?token=` strip; profile create/edit/delete + edit-selects + server-side selection persistence + import-modal validation; Routing: local subnets save→routing.json, exit rules add/rename/dup-validation/delete-with-demotion, group create/+pattern/mirror rows/save with issued ids, master switch, observe-dns toggle, capture error path; DNS card: gateway-mode hiding, custom DoH URL save+persist; Firewall add (port-range validation, badges, fmtPorts)/delete; Statistics cards + cum line; Logs tail (SSE live). NOT exercised (no mesh server/TUN in this environment — deployment-time verification): connect/disconnect under a live tunnel, gateway switching, peers table with data, real captured domains + add-to-rules, SSE reconnect after server restart, out-of-band CLI edit refresh, advertised-LANs card (exit-capable platform).

## Summary

Replace the desktop client's embedded web control plane (`src/IdNet.Client.Core/Web/static`: vanilla `index.html` + `app.js` ~1290 lines + `style.css`) with a React app built by Vite into ONE self-contained `index.html` (JS+CSS inlined via `vite-plugin-singlefile`). The generated file is committed back to `Web/static`, so the .NET side — embedded resources, `EmbeddedUi`, single-file deploy — stays byte-for-byte unchanged and dotnet builds never need Node.

## Context

- Current UI: 4 pages (Connection / Routing / Firewall / Logs) + token gate; live state over SSE (`/api/events?token=…`) plus polling for access rules and captured domains; all API calls go to local ASP.NET Core endpoints under `/api/*` with the per-run token.
- Hard constraints that shaped the chosen options:
  - The UI ships **inside the binary**: `<EmbeddedResource Include="Web\static\**" />` in `IdNet.Client.Core.csproj`, loaded by `EmbeddedUi.Load(…, "IdNet.Client.Web.static.")`. Single-file deploy is a requirement — no web folder next to the exe.
  - `EmbeddedUi.Serve` (src/IdNet.Client.Core/Web/EmbeddedUi.cs:35) serves **flat paths only** (any `/` → 404). A normal Vite build emits `assets/index-<hash>.js`, which would force a server-side change; the single-file output sidesteps that entirely.
- Chosen options (agreed with the author): **A** — Vite + React, single-file bundle, zero C# diff; **C2** — generated dist committed to `Web/static`, regenerated manually on dev machines (there is no CI in this repo and `scripts/build.sh` must keep working without Node).
- Related: server admin UI (`src/IdNet.Server/Web/static`) has the same vanilla pattern but is OUT of scope here. KB doc describing the desktop client incl. its web UI: `knowledge-base/clients/desktop-client.md`.

## Scope

In:

- New npm project at `src/IdNet.Client.Core/Web/ui` (React + TypeScript, Vite, `vite-plugin-singlefile`; `build.outDir = ../static`).
- Full 1:1 port of all four pages, the token gate, modals and toasts; API contract (`/api/*`, SSE) untouched.
- Existing `style.css` carried over as-is (same class names); no visual redesign.
- Generated single-file `index.html` committed into `Web/static`; old `app.js` / `style.css` / hand-written `index.html` deleted in the final swap commit.
- `.gitignore`: add `src/IdNet.Client.Core/Web/ui/node_modules/`.
- Convenience script `scripts/ui-build.sh` (npm install + build) and a short "how to rebuild the UI" note so C2 regeneration is reproducible for any dev.

Out:

- Any change under `Web/*.cs`, csproj, or API endpoints — by design of option A there must be none.
- Server admin UI (`IdNet.Server`), Android client (no web UI).
- New features / UX changes beyond porting; Tailwind/CSS-in-JS migration; state libraries (Redux/Zustand); CI integration (none exists yet).

## Acceptance Criteria

- [x] `Web/static` contains exactly one committed file: the generated single-file `index.html`; old vanilla files removed from git.
- [x] `dotnet build` / `scripts/build.sh` succeed on a machine **without Node installed**; no C# or csproj diff in the branch (`git diff --stat src/IdNet.Client.Core/Web/*.cs*` empty). (Node is never invoked by the dotnet path — no npm targets in the csproj, no node references in build.sh; both ran clean here.)
- [ ] Functional parity verified manually against a running client (Linux minimum): token gate + wrong-token error; profile CRUD, import-config flow, connect/disconnect; live stats and SSE reconnect after server restart; Routing page fully working (local subnets, DNS modes incl. custom DoH URL, advertised LANs when supported, exit rules with groups, captured-domains capture/filter/add-to-rules); Firewall peers + access-rule add/delete/toggle incl. out-of-band CLI edit refresh; Logs tailing; toasts and modals behave as before. — **partial**: every UI interaction verified against a running client; live-tunnel scenarios (connect/disconnect, gateway switching, real captures, SSE reconnect, CLI-refresh) deferred to deployment-time verification, see Status above.
- [x] `npm run build` in `Web/ui` is deterministic enough that a rebuild of unchanged sources produces no diff (or an explained, accepted one). (Byte-identical: md5 `a80a51dedced79ac9febc092f5fad530` across rebuilds.)
- [x] KB updated via the knowledge-base skill (`knowledge-base/clients/desktop-client.md`: UI is now React/Vite single-file; how to rebuild it).

## Approach

1. **Scaffold** `Web/ui`: package.json (private; scripts `dev` / `build`; engines node >= 20), tsconfig, vite.config.ts with `@vitejs/plugin-react` + `vite-plugin-singlefile`, `outDir: '../static'`. Verify a hello-world build lands in `Web/static/index.html`.
2. **Shell first**: token gate (`#gate` flow incl. error display and "change token" logout), header (conn state, version), nav with page switching — mirroring app.js's global `state` object as one typed store module + React context/reducer; a typed `api()` fetch wrapper ported from app.js:72; an SSE hook porting `connectSse()` reconnection logic verbatim.
3. **Port pages in order of dependency**: Connection (profiles table, connect toggle, exit-node panel, statistics incl. drops) → Routing (the largest chunk: local subnets, DNS settings, advertised LANs, per-domain exit rules with groups + captured-domains capture/filter/add-to-rules and its polling) → Firewall (peers table, access rules + out-of-band poll) → Logs (`appendLog` tail).
4. **State/data**: plain React state/context — no extra libraries; SSE-driven updates replace the imperative `render*()` calls with derived rendering; keep the two existing polls (access rules, captured domains) as-is in effects. Pure helpers (`fmtBytes`, `fmtRate`, `cidrsOverlap`, `canonicalizeExitRules`, …) ported verbatim into a utils module for easy diffing against app.js.
5. **Atomic swap**: intermediate commits touch only `Web/ui` sources (local builds are not committed); the final commit deletes the three old static files and adds the generated `index.html`. Rationale: every build before the swap still embeds the working vanilla UI, so no half-migrated state ever ships; parity is verified once against a live tunnel at the swap.
6. **Wrap-up**: `.gitignore` entry, `scripts/ui-build.sh`, KB update (knowledge-base skill), plan status → completed with commit ref.

## Risks & Open Questions

- **Stale committed dist** — C2's main hazard: a dev edits `Web/ui` sources but forgets to rebuild+commit, so the binary ships an old UI. Mitigations now: documented procedure + `scripts/ui-build.sh`; review checklist item "dist regenerated". A CI job that re-runs `npm run build` and fails on diff is the real fix — deferred until this repo has any CI (open question).
- **Behavioral subtleties lost in translation** — SSE reconnect timing, token-gate edge cases, modal state. Mitigation: port logic 1:1 from app.js (kept in git history for reference) and run the parity checklist above before merging; no API changes means server-side tests are unaffected either way.
- **Single-file size**: React + bundle inline ≈ 300–500 KB of HTML served from memory on 127.0.0.1 — acceptable, but watch it if features grow (revisit option B / nested assets then).
- Open: unit tests for the ported pure helpers via Vitest — include in this plan or defer? Default here: **defer** (manual parity checklist covers behavior; no JS test infra exists yet).
- Open: package manager + Node pinning — default npm, `engines >= 20`; adjust if the team standardizes on pnpm/bun.
