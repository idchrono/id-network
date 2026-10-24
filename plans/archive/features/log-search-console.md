---
type: feature
status: completed
created: 2026-10-24
updated: 2026-10-24
---

# Log search console (client & server Web UI)

## Status: Completed (2026-10-24 — 5bf817b)

## Summary

Replace both current log viewers (client `LogsPage` substring filter over a 400-line SSE buffer; server admin Logs tab with manual from/to/level/q form) with one shared **search-terminal** experience built for large day files: a structured query panel (level facets, text + exclude, case-insensitive / regex flags, time presets), cursor-paged newest-first results read backwards from disk, match highlighting with n/m navigation, inline ±N context expansion per row, follow mode on the server, and full-result download. The backend grows an efficient reverse-chunk paged reader in `LogFileReader`; the contract extends additively (`qnot`, `re`, `ci`, `levels`, `sort`, `limit`, `cursor`). No third-party JS libraries — vanilla React + CSS throughout.

## Context

Current state (knowledge-base: [file-logging](../../knowledge-base/features/logging/file-logging.md), guide: [incident-log-analysis](../../knowledge-base/guides/incident-log-analysis.md)):

* Client ([LogsPage.tsx](../../src/IdNet.Client.Core/Web/ui/src/pages/LogsPage.tsx)): live SSE tail capped at `LOG_CAP = 400` in the store; the substring filter only searches loaded lines — the API can serve history but the UI never asks for it. Warn/error rows open the ±50-line incident modal (kept untouched by this plan).
* Server ([LogsPage.tsx](../../src/IdNet.Server/Web/ui/src/components/LogsPage.tsx)): manual search form over `GET /api/logs`; no auto-refresh; paste box consumes the client's `from=/to=` copy block.
* Both endpoints call [LogFileReader.Query](../../src/IdNet.Core/Logging/LogFileReader.cs) which scans **forward** through all intersecting day files and caps at 5000, keeping earliest-first on truncation — slow on hundreds of thousands of lines and it loses the newest matches. This is the core thing to fix ("logs can be a lot").
* Each SPA ships embedded inside its own binary (`Web/ui` → vite singlefile → static), so UI and `/api/logs` are always version-paired: additive contract changes carry zero mixed-version risk. What must stay stable: the on-disk line format `[<ISO-UTC ms>] [<level>] <message>` and the incident copy-block format (new servers keep parsing blocks copied from old clients).

Constraints from the decision record: powerful search terminal is the primary axis; **no** cross-node log aggregation in server admin; vanilla React + CSS only; structured fields chosen over grep query syntax (hybrid B′); server follow mode wanted; one-line nowrap rows with click-to-expand accepted.

## Scope

**Included**

1. Shared `LogConsole` component used by both SPAs (new common source folder).
2. Cursor-based reverse paged reader in `IdNet.Core.Logging.LogFileReader`.
3. Additive `/api/logs` extension on both sides + `/api/logs/download`.
4. Client Logs page gains a Search tab backed by LogConsole (Live SSE tab unchanged).
5. Server Logs tab rebuilt on LogConsole, keeping the paste box, plus follow polling.
6. Tests for reader paging, endpoint params, and both console UIs.

**Excluded**

* Aggregating client logs into the server admin UI (explicitly rejected).
* Histogram / stats endpoint (`/api/logs/stats`) — future phase on top of these cursors.
* Changes to: file format, rotation/retention, ring buffers, SSE frame shape, Android buffer-only model, the client incident modal and copy-block workflow, legacy no-params response shapes (`{ lines }`, newest ~500 default view).

## Acceptance Criteria

- [x] Both Web UIs show log search built from the same shared component; identical controls, row rendering, highlighting and navigation semantics.
- [x] A query with any combination of {level facet set, q, exclude, ci, re, time window} returns correct matches over full day files, not just a loaded buffer; results are paged newest-first via `cursor`/`nextCursor` with "load older" continuing exactly where the previous page ended (no dupes/gaps across pages, including when new lines are appended mid-pagination).
- [x] On a synthetic large day file, first page (limit 200) is served without reading the whole file (reverse reader touches only what it needs up to its work cap), and regex queries cannot exceed the per-request scan caps. *(Demonstrated at 500 k-line/~23 MB scale: newest-200 correct with cursor landing <512 KiB below EOF, WorkCapped=false; block-scan caps unit-tested.)*
- [x] Match hits are highlighted in rows; an `n/m` counter navigates between matches within loaded results (Enter / Shift+Enter); clicking a row expands full message + ±N context lines fetched around that entry's timestamp.
- [x] Server Logs tab has a follow toggle that appends newer entries (~2 s polling, deduped); client Live tab keeps SSE behavior byte-for-byte as today, incident modal still works.
- [x] Query state survives reload and Back/Forward via URL hash on both UIs.
- [x] `/api/logs/download?<same filters>` streams matching rendered lines as a text attachment.
- [x] Legacy shapes untouched: no-param client `{ lines }`, server default newest ~500, copy-block paste still accepted by the server from old clients.
- [x] `dotnet test` + both SPA vitest suites green; existing `logs-incident.test.tsx`, `logs-modal.test.tsx` pass or are migrated with equivalent assertions.

## Approach

### Phase 0 — shared UI plumbing

* New folder `src/IdNet.WebShared/logconsole/` (pure TS/TSX, no deps beyond React). Wire into both SPAs with a path alias: `"@shared/*": ["../../../IdNet.WebShared/*"]` in each `tsconfig.json` (`baseUrl`-relative) and `resolve.alias` in each `vite.config.ts`; vitest inherits the vite config so tests resolve it too. No npm workspace changes.

### Phase 1 — core reader: paged reverse scan

In [LogFileReader.cs](../../src/IdNet.Core/Logging/LogFileReader.cs), keep `Query()` exactly as-is (legacy paths depend on it) and add:

```csharp
public sealed record LogPageQuery(
    DateTime? FromUtc = null, DateTime? ToUtc = null,
    IReadOnlySet<LogLevel>? Levels = null,   // explicit set; null = all
    string? Contains = null, string? Exclude = null,
    bool CaseSensitive = false, bool Regex = false,
    int Limit = DefaultMaxEntries);

// Newest-first page + opaque cursor ("load older"). Cursor encodes (day yyyyMMdd, byte offset exclusive upper bound).
public static (IReadOnlyList<LogEntry> Entries, string? NextCursor, bool WorkCapped) QueryBackward(
    string directory, string prefix, LogPageQuery q, string? cursor = null);
```

* Day selection reuses the existing filename intersect logic, iterated **descending**. Within a day: open with `FileShare.Read` (same posture as today's readers vs the sink), seek to the cursor offset or EOF, read backwards in ~256 KiB blocks, stitch line boundaries (skip a leading partial line unless its start is file position 0 — standard tail-stitch), parse each candidate with `LogEntry.TryParse`, apply filters.
* Filter semantics: window inclusive both ends; `Levels` set membership; `Contains`/`Exclude` ordinal when `CaseSensitive`, `OrdinalIgnoreCase` otherwise; `Regex` compiled with `RegexOptions.NonBacktracking | RegexOptions.IgnoreCase?` over the message only. Invalid regex → caller-side 400 before reaching here.
* Cursors: base64 of `<day>:<byteOffset>` where offset points just past the last consumed line boundary; when a day exhausts, the cursor moves to the previous day at "EOF sentinel". Cursor stability across appends: offsets into already-written bytes stay valid because the sink only appends; new lines sit above any issued cursor and never shift it.
* Work caps per call: stop after scanning `MaxScanBytes = 32 MiB` or 1000 ms elapsed, return what matched so far with `WorkCapped = true` and a resumable cursor. Corrupt/unreadable files skipped silently like today.

### Phase 2 — endpoints (both sides, additive)

In [LogsEndpoints.cs](../../src/IdNet.Server/Web/LogsEndpoints.cs) and [StatsLogEndpoints.cs](../../src/IdNet.Client.Core/Web/StatsLogEndpoints.cs):

* New query params on `GET /api/logs`: `qnot` (exclude substring), `re=1`, `ci=1`, `levels=info,warn,error` (set; takes precedence over legacy floor `level` when both present), `sort=newest|oldest` (**default stays oldest** → existing responses unchanged), `limit` (clamped ≤ 5000), `cursor`. Response gains optional `nextCursor`; `truncated` keeps its meaning (more matches exist past the served window). Bad regex / bad cursor → `400 {error}` in the established wording style.
* `sort=newest` routes through `QueryBackward`; ring merge ([ServerLog.Recent()](../../src/IdNet.Server/Logging/ServerLog.cs) / [AppLog.Entries()](../../src/IdNet.Client.Core/AppLog.cs)): for a newest-first first page whose scan reached "now" (no `to` or `to` ≥ now), prepend matching ring entries newer than the file coverage, deduped on the existing `(ts ticks, level, message)` key — same merge as today, just ordered head-side. Subsequent pages (`cursor` set) are pure-file: everything above the cursor is either already shown or not older-than-cursor.
* New `GET /api/logs/download?…`: same filters, no cursor; streams `text/plain` attachment of `LogEntry.Render()` lines chronologically with a generous byte cap (~64 MiB); auth exactly like every other route.

### Phase 3 — shared LogConsole component

`src/IdNet.WebShared/logconsole/`:

* `types.ts` — `WireLogEntry`, `PageParams`, `Fetcher = (p: PageParams) => Promise<{entries, nextCursor?, truncated}>`, `FollowCtl`.
* `queryState.ts` — serialize/restore all controls to/from URL hash (`#/logs?q=…&levels=warn,error&ci=1&from=…&to=…&sort=newest`) + relative-time presets resolver (`15m/1h/6h/today/custom` chips → from/to UTC).
* `highlight.ts` — given q/ci/re semantics, return match ranges per row for `<mark>` rendering (mirror server matching rules client-side so highlights never disagree with results).
* `LogConsole.tsx` — controls row(s): level facet checkboxes, text input, exclude input, ci/re checkboxes, time preset chips + two `datetime-local` fields, search button (manual trigger preserved; Enter in inputs runs it). Results pane: hand-rolled windowed list — fixed-height rows (`white-space: nowrap`, horizontal scroll), render only the visible slice ±overscan (~80 LOC of scroll math); n/m counter with Enter/Shift+Enter cycling matches across loaded pages; "load older" button consuming `nextCursor`; optional follow toggle driving `pollNewer` (server) or subscribing SSE (client); row click expands an inline detail block showing the full message plus ±N (=20) context lines fetched via the existing filtered `from=/to=` query.

### Phase 4 — client Logs page

[LogsPage.tsx](../../src/IdNet.Client.Core/Web/ui/src/pages/LogsPage.tsx) becomes two sub-tabs: **Live** (existing buffer/follow/incident code path untouched, including the incident modal and copy block) and **Search** (LogConsole against own `/api/logs`). Store reducer for `logLines` unchanged → `store.test.ts` / `logs-toasts.test.tsx` unaffected.

### Phase 5 — server Logs tab

[LogsPage.tsx](../../src/IdNet.Server/Web/ui/src/components/LogsPage.tsx) rebuilt on LogConsole against admin `/api/logs`: keep the paste box (fills from/to like today) above the console controls; add follow toggle (2 s poll newest-since-last-ts through the same endpoint, deduped). Manual-search-only design is superseded by this plan's decision record; download button hits `/api/logs/download`.

### Tests

* Core: new `LogFileReaderPagingTests` — reverse pages equal forward-query reference in reverse over generated files incl. corrupt lines; cursor stability with concurrent appends mid-pagination; work-cap partial + resumable; ci/re/exclude semantics; day-boundary cursors.
* Endpoints: extend existing Web host tests with param matrix (`levels` vs floor precedence, bad regex/cursor 400s, ring merge head-side, download content-type + cap).
* UI: shared-console unit tests (queryState round-trip via hash, highlight ranges, windowing math); migrate `logs-modal.test.tsx`; keep `logs-incident.test.tsx` green; fakeServers gain paged responses.

## Alternatives Considered

* **A — sharpened form** (ci/re/sort params only, no paging): lost on volume — forward scan + hard 5000 cap cannot serve "logs can be a lot"; also leaves the two viewers diverging.
* **B — grep-syntax console** (`level>=warn /re/ -word -15m` compiled to params): user chose structured fields instead (hybrid B′) — same backend, friendlier discoverability.
* **C — dataset explorer with histogram brush**: needs an extra stats/count subsystem + custom brush component (~XL); deferred as a future phase that will reuse these very cursors.
* **Server-side aggregation of client logs**: rejected outright by the user (clients are behind NAT; out of scope).
* **Third-party log-viewer/virtualization libs**: ruled out by the vanilla React + CSS constraint.

## Risks & Open Questions

* **Ring/file merge under newest-first pagination** is the subtlest correctness spot (dupes/gaps at the live edge) — covered by dedicated endpoint tests before UI work starts.
* **Reverse tail-stitch vs the flush-per-line sink**: partial last line must never parse as an entry; reader opens files read-share-compatible with `FileLogSink`; test against a live-appending file.
* **Regex cost**: mitigated by `NonBacktracking` + scan caps; if pathological patterns still show up, tighten caps rather than drop the flag.
* Build wiring of the shared folder through `tsc`, vite and vitest on both SPAs is new infrastructure — validate in Phase 0 before writing console code.
* Deferred details (non-blocking): exact param spellings may shift during implementation; follow poll interval fixed at ~2 s unless field feedback says otherwise; histogram/stats explicitly left to a later feature.

## Implementation Result

**Status:** completed · **Date:** 2026-10-24 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Shared folder wiring (@shared alias ×2 SPAs) | done | `src/IdNet.WebShared/logconsole/` + tsconfig `paths`/vite `resolve.alias` in both SPAs; proof-import assertions in each suite. |
| 2 | Core reverse paged reader (QueryBackward) | done | `LogPageQuery` + `QueryBackward` (descending days, 256 KiB stitched backward reads, base64 `<day>:<offset>` cursors, 32 MiB/1000 ms work caps); 15 new paging tests incl. append-between-pages and newest-200-of-500k reading ≤2 blocks. |
| 3 | Server /api/logs extension + download | done | Additive params (`qnot/re/ci/levels/sort/limit/cursor`, `nextCursor`), head-side ring merge first-page-now, `/api/logs/download` streaming attachment (+ uncapped lazy `LogFileReader.Enumerate` seam for it); 8 new API facts. |
| 4 | Client /api/logs extension + download | done | Same contract mirrored on the client endpoint incl. missing-dir/ring-only posture and `idnet-client-*` download; legacy `{lines}`/filtered key-frozen snapshots asserted raw; 8 new facts. |
| 5 | Shared console core logic | done | `types.ts`/`queryState.ts` (hash round-trip, presets, minimal-param builder)/`highlight.ts` mirroring server matching semantics; thin test tables in both SPAs. |
| 6 | LogConsole React component | done | Controls row, hand-rolled fixed-height windowing (~50 LOC), `<mark>` + n/m cycling, load-older via cursor, follow polling with viewport anchoring, pinned detail pane w/ ±20 context (design: keeps rows exactly 24 px so measurement-free virtualization stays honest). tsconfigs gained react path mirrors for shared JSX sources. |
| 7 | Client Logs page Search tab | done | Live/Search sub-tabs (`#/logs/search`, store `logsSub`, router-hash compatible per hash-a11y); Live path byte-behavior unchanged incl. incident modal; paged fakeServer; 6 new tests (buffer preserved across tabs, hash restore, single EventSource). |
| 8 | Server Logs tab rebuild on LogConsole | done | Paste box kept above controls (old copy blocks still land, ±30 min fallback intact); follow toggle ~2 s while toggled; authorized blob download carrying committed filters; logs-modal migrated + follow/download tests. |
| 9 | Update knowledge-base | done | Via the skill's flow: file-logging feature doc, incident-log-analysis guide, web-api-contract, desktop-client concept refreshed against actual endpoint code; index/README/log.md updated; stale LogsModal references removed. |

**Changed areas:** IdNet.Core logging reader · server Web endpoints + admin SPA Logs tab · client Core Web endpoints + client SPA Logs page/store/router · new shared `src/IdNet.WebShared/logconsole` module set · both embedded static bundles regenerated · knowledge-base docs.
**Verification:** final states — dotnet test 1353+/1353 green at T03, 1360+ at T04 (single known-flaky net-integration failure passed standalone on re-run); build warning-clean throughout; client SPA vitest **205/205**, server SPA vitest **37/37**; all four `npm run build`s pass incl. join/downloads modes; legacy response shapes proven byte-stable by raw-key assertions.
**Manual checks remaining:** browser walkthrough of both consoles at ~1200/1440/1920px dark+light (controls wrap, virtualized scroll feel at 5000 loaded rows); live follow against a really appending server; copy block from an OLD client build pasting into the NEW server tab; download opens as text in-browser with filters applied.
