---
type: Component
title: File logging + incident analysis (client & server)
description: Shared async daily-rotated file sink with levels (info/warn/error, UTC line format), wired into the desktop client and the coordination server; per-side GET /api/logs query endpoints (facet filters q/qnot/re/ci/levels, newest-first cursor paging) plus GET /api/logs/download streaming attachments, and one shared LogConsole web component embedded in both SPAs' Logs views alongside the client's clickable ±50-line incident window.
tags: [logging, observability, web-ui, diagnostics]
status: stable
generated: { by: agent/opencode, at: 2026-10-24T12:00:00Z }
sources:
  - id: loglevel
    resource: src/IdNet.Core/Logging/LogLevel.cs
    title: LogLevel enum (Info < Warn < Error)
  - id: logentry
    resource: src/IdNet.Core/Logging/LogEntry.cs
    title: LogEntry record — canonical render `[<ISO-UTC ms>] [<level>] message` + exact round-trip TryParse
  - id: sink
    resource: src/IdNet.Core/Logging/FileLogSink.cs
    title: Async bounded-channel daily sink (8192, drop-newest counted, prune >7 days, flush-per-line)
  - id: reader
    resource: src/IdNet.Core/Logging/LogFileReader.cs
    title: Static day-file query reader — forward Query (inclusive window, level floor/exact, ordinal contains, cap 5000), uncapped lazy Enumerate for downloads, reverse ~256 KiB-block QueryBackward with base64 `<yyyyMMdd>:<offset>` cursors + 32 MiB/1000 ms work caps (LogPageQuery options record)
  - id: applog
    resource: src/IdNet.Client.Core/AppLog.cs
    title: Client AppLog — levels + dual-format ring buffer + desktop-only sink attach
  - id: clienthost-attach
    resource: src/IdNet.Client.Core/App/ClientHost.cs
    title: THE attach/detach point for the client sink (desktop entry paths only)
  - id: serverlog
    resource: src/IdNet.Server/Logging/ServerLog.cs
    title: Server logger — stdout mirror + 500-entry ring + <data>/logs/server-YYYYMMDD.log sink
  - id: program-init
    resource: src/IdNet.Server/Program.cs
    title: ServerLog.Initialize(dataDir) right after --data resolves; every former Console.WriteLine site now leveled; the always-on connection-lifecycle channel wired to ServerLog.Info/Warn/Error (default → Error), diag sink still IDNET_VERBOSE-gated
  - id: coord-server-log
    resource: src/IdNet.Core/Coordination/CoordinationServer.cs
    title: Always-on leveled log channel — per-control-connection lifecycle lines (accept, close incl. `(never registered)`, first-frame-timeout close) + handler-fault Warn WITHOUT IDNET_VERBOSE; first control-frame read bounded by ctor timeout (null → 30 s, non-positive → no bound); `_diag` stays verbose-gated
  - id: client-api
    resource: src/IdNet.Client.Core/Web/StatsLogEndpoints.cs
    title: Client GET /api/logs — legacy {lines} vs filtered {entries:[{tsUtc,level,message}]} merged ring+files; additive qnot/re/ci/levels/sort/limit/cursor params + paged newest answers with nextCursor; GET /api/logs/download text attachment (~64 MiB cap)
  - id: server-api
    resource: src/IdNet.Server/Web/LogsEndpoints.cs
    title: Server GET /api/logs — {entries,truncated[,nextCursor]}, default newest ~500, filtered query + same additive param set as the client; GET /api/logs/download text attachment (~64 MiB cap)
  - id: client-sse
    resource: src/IdNet.Client.Core/Web/EventsEndpoint.cs
    title: SSE log frame now {line, level, tsUtc}
  - id: logs-page-ui
    resource: src/IdNet.Client.Core/Web/ui/src/pages/LogsPage.tsx
    title: Client Logs page — Live | Search sub-tabs (#/logs/search); Live keeps SSE tail + clickable warn/error rows → incident modal (±50 lines, prev/next, copy block); Search lazy-mounts the shared LogConsole
  - id: logs-utils-client
    resource: src/IdNet.Client.Core/Web/ui/src/utils.ts
    title: INCIDENT_CONTEXT_LINES=50, effectiveLogLevel, incidentCopyText/incidentFetchRanges helpers
  - id: server-ui-modal
    resource: src/IdNet.Server/Web/ui/src/components/LogsPage.tsx
    title: Admin SPA Logs tab rebuilt on the shared LogConsole — paste box kept above the controls (copy blocks still land), authorized blob download of the current filters, ~2 s follow poll via sort=newest pages
  - id: webshared-logconsole
    resource: src/IdNet.WebShared/logconsole/
    title: Shared console modules (@shared alias wired into BOTH SPAs via tsconfig paths + vite resolve.alias) — types.ts wire shapes, queryState.ts control state + hash round-trip + preset windows, highlight.ts match ranges, LogConsole.tsx virtualized viewer (facets / paging / detail pane / follow toggle)
  - id: paging-tests
    resource: tests/IdNet.Tests/LogFileReaderPagingTests.cs
    title: QueryBackward contract tests — day-crossing cursors, work-cap resume at line boundaries, filter parity with forward Query

---

# Purpose

Before this feature logs lived only in memory and the journal: a 500-line client ring buffer mirrored to stderr,
and ~30 raw `Console.WriteLine` calls on the server — nothing survived a restart, so post-incident analysis was
impossible. Now **both sides write daily-rotated log files (7-day retention)** through one shared core sink, and
**both web UIs share one log-search console**: an operator who sees a warn/error line in the client's Logs page
clicks it, gets the ±50-line context window with UTC timestamps, copies a parseable `from=`/`to=` block, pastes it
into the server admin UI's Logs tab, and refines with level facets / text filters / preset windows over paged
newest-first queries — downloading any filtered slice as a file. The classic flow still works exactly as designed;
the plan log-search-console added the structured search surface, cursor paging and downloads on top. The wire
protocol is untouched; Android stays buffer-only by design (plan file-logging-incident-analysis).

# Interface

## Core (`src/IdNet.Core/Logging/`, namespace `IdNet.Core.Logging`)

* **`LogLevel`** — `Info < Warn < Error`; the on-disk/on-wire token is the lowercase name.
* **`LogEntry`** — immutable `(TimestampUtc, Level, Message)`; timestamps normalize to UTC at construction.
  `Render()` produces the canonical line `[2026-10-19T12:33:05.123Z] [warn] message` (ISO-8601 UTC with ms — fixed
  width, so cross-machine timestamp matching works); `TryParse` reads exactly that form back and rejects anything
  else as corrupt. Render → parse is an exact round-trip even for empty messages.
* **`FileLogSink(directory, prefix)`** — the async writer shared by both sides: callers hand entries to
  `Enqueue`, which never blocks (bounded channel capacity 8192; when full the **newest entry is dropped and counted**,
  and one `[warn] log writer: dropped N line(s)…` marker lands in the file once per queue drain). One background task appends
  `<dir>/<prefix>-YYYYMMDD.log` named by UTC date, rotates on day rollover, prunes files older than **7 whole days** at startup
  and after each rotation, flushes every line as written (correctness over throughput), opens with `FileShare.Read` so the query
  reader can tail a live file. IO failure never escapes: writes degrade to counted drops; `Dispose` drains what was accepted then closes.
* **`LogFileReader.Query(dir, prefix, fromUtc?, toUtc?, minLevel?, exactLevel?, contains?, maxEntries=5000)`** — static
  query over the day files: inclusive UTC window (only intersecting day files are opened), level floor and/or exact
  level, ordinal case-sensitive substring match; corrupt lines skipped silently, missing directory yields empty. Results chronological, hard cap `DefaultMaxEntries = 5000`.
* **`LogFileReader.Enumerate(dir, prefix, fromUtc?, toUtc?)`** — uncapped forward lazy stream over the same file selection
  (the download counterpart of `Query`): no entry cap, no materialization, only the timestamp window pre-filters — level/text predicates
  ride caller-side so one pass serves every combination. Used by both `/api/logs/download` endpoints.
* **`LogFileReader.QueryBackward(dir, prefix, LogPageQuery q, cursor?)`** — newest-first page + opaque resumable cursor for "load older".
  Day files iterate DESCENDING; within a day the file is scanned backwards in ~256 KiB blocks with line-boundary stitching, so a line can never
  slip between two pages or blocks. Cursor format: base64 `<yyyyMMdd>:<byteOffset>` (`-1` = EOF-of-day); it caps which days/offsets later pages may
  read, and sink appends never invalidate issued cursors. Filters per `LogPageQuery`: inclusive UTC window, explicit level-set membership when
  non-null, `Contains` must match AND `Exclude` must not (ordinal or case-insensitive), regex mode matching the MESSAGE only under
  `NonBacktracking`. The scan stops at `Limit` matches, after **32 MiB read**, or after **~1000 ms**: the latter two return what matched so far
  with `WorkCapped = true` and a resumable cursor at the reached line boundary. Garbage cursor / missing dir / IO trouble → empty page, never throws.

## Client (`AppLog`, namespace `IdNet.Client`)

* `Add(string)` is **Info** (source-compatible with every legacy call site); new `Warn`/`Error` mark severity.
* The ring buffer keeps BOTH renderings per line: the byte-identical legacy `HH:mm:ss.fff message` for
  `Snapshot()` / stderr mirror / SSE `line`, and a structured UTC-ms entry for files and queries — so they can never drift,
  and buffer/file entries dedupe identically in `/api/logs`.
* The sink is attached **only from desktop process entry paths** (`ClientHost.RunAsync` calls
  `AttachFileSink()`; graceful shutdown calls `DetachFileSink()`) at `<ConfigPaths.Directory>/logs/idnet-YYYYMMDD.log` — on Linux
  `$XDG_CONFIG_HOME/idnet/logs/`, defaulting to `~/.config/idnet/logs/`. **Android has its own separate buffer-only
  `AppLog` class** (`src/IdNet.Client.Droid/AppLog.cs`) and never writes files. The stderr mirror (journald for the service) is unchanged.

## Server (`ServerLog`, namespace `IdNet.Server.Logging`)

* Public `Info/Warn/Error(string)`; every former `Console.WriteLine` log site in `Program.cs` goes through it while
  mirroring to **stdout byte-identically** — journald output keeps the same text and order. Five runtime-failure lines moved from
  stderr to stdout (the NetworkStore drift-warning callback → Warn, mesh-listener bind/rebind failures + web-ui/download-endpoint start
  failures → Error); merged journal output is unchanged in content. Lifecycle = Info; `[diag]` still rides the `--verbose` gate at Info; refusals/revocations and named failure paths are Warn/Error. Before
  `Initialize(dataDir)` (called right after `--data` resolves) calls mirror + buffer only; `Shutdown()` flushes last in teardown.
* Per-control-connection lifecycle lines — the accept line (`tcp: connection from …`), the close line with its WHY-suffix
  (`(never registered)` / `(data-link node=…)`), and a no-first-frame-within-Ns timeout close — plus handler-fault warnings now land at
  Info/Warn **WITHOUT verbose** through an always-on leveled channel (plan startup-connect-self-heal task 03): the incident that motivated it
  was undiagnosable precisely because every line sat behind a gate. The per-connection `_diag` telemetry stays behind `IDNET_VERBOSE=1`. Each
  connection's first control-frame read is bounded by a constructor timeout (default **30 s**; non-positive = legacy unbounded) so an
  accepted-but-silent client cannot hold the socket forever — later reads stay unbounded.
* Files: `<data>/logs/server-YYYYMMDD.log`. Live ring ≤500 entries (`Recent()`, internal). **Accepted trade-off:** the startup banner —
  including `psk in use` and the admin token line — now also lands in the file, which is operator-owned on a loopback admin host.
* **Deploy note**: set `IDNET_VERBOSE=1` on service units when debugging reachability/NAT issues — it turns on the `[diag]` per-frame telemetry (where frames actually went, relay counters); without verbose you see control connections come and go (and why) but not where their data-plane traffic flowed.

## Query endpoints (both sides)

| side | no filter params | filtered (`from`/`to`/`level`/`q`/`qnot`/`re`/`ci`/`levels`) | `sort=newest` (paged) | errors |
|---|---|---|---|---|
| client `GET /api/logs` ([desktop-client.md](../../clients/desktop-client.md)) | legacy `{ lines }` = ring snapshot, byte-for-byte unchanged | `{ entries: [{ tsUtc, level, message }] }` — day-file slices merged with the live ring, deduped on exact (timestamp-ms, level, message), chronological, Take(`limit`) — **no `truncated` key** (shape frozen from before paging existed) | `{ entries }` newest-first + `truncated` + optional `nextCursor`; first page whose window reaches now merges unflushed ring lines in at the head (shared dedupe key); a missing log dir (Android buffer-only) answers from the ring alone | `401 {error}`; bad param → `400 {error}` (table below) |
| server `GET /api/logs` ([web-api-contract.md](../../server/web-api-contract.md)) | newest ~500: today's file tail + ring, deduped, `{ entries, truncated }` (`truncated` when older lines were dropped from the top of that window) | filtered query over ALL day files via `LogFileReader`, earliest-first capped at `limit`; `truncated` true when the reader stopped at the cap or the merged set overflowed it | same paged shape/semantics as the client | same shape — loopback admin UI, token-gated like every other route |

`sort=newest` is itself the paging switch on both sides: with no other filter the client still leaves legacy mode and answers paged.
Paged answers carry `nextCursor` only while older content remains (null omitted from JSON), and `truncated = workCapped || nextCursor !== null`.

### Parameter contract (identical parsing on both endpoints)

| param | behavior (as parsed in code) | invalid value |
|---|---|---|
| `from`, `to` | **inclusive** UTC ISO timestamps; any ISO-8601 instant parses, naive values read as UTC | `400 bad 'from'/'to' — expected a UTC ISO timestamp …` |
| `level` | **floor**: `warn` matches warn AND error; tokens case-insensitive | `400 bad 'level' — expected info\|warn\|error` |
| `levels` | explicit comma set (`info,warn,error`), each token trimmed + lowercased; takes precedence over the floor when both present (the floor must still parse); empty segments are invalid | `400 bad 'levels' — expected comma-separated info\|warn\|error` |
| `q` | ordinal **case-sensitive substring** by default; with `re=1` a .NET regex (`Compiled \| NonBacktracking`) matched against the MESSAGE only (never the timestamp/level prefix) | `400 bad 'q' — invalid regular expression` (regex mode only) |
| `qnot` | exclusion: rows whose message contains it never appear. Always a substring compare under ci — even in regex mode, and never highlighted | — |
| `ci`, `re` | flag params: presence means on (`ci=1`), an explicit `0` keeps them off so copied URLs stay valid | — |
| `sort` | `newest` \| `oldest`; default `oldest` — every pre-existing response stays byte-identical | `400 bad 'sort' — expected newest\|oldest` |
| `limit` | integer ≥ 1; values above 5000 **clamp silently**; absent → the reader's own cap | non-integer or < 1 → `400 bad 'limit' …` |
| `cursor` | opaque base64 `<yyyyMMdd>:<offset>` from a previous paged answer (`-1` = EOF-of-day); shape-validated before any file IO; valid ONLY with `sort=newest` | wrong shape / used without sort=newest → `400 bad 'cursor' …`; well-formed but undecodable cursors reach the reader as "empty page" |

Query params can never steer paths: only `<prefix>-YYYYMMDD.log` names inside each side's own logs directory are opened. The client SSE `log` frame grew additively to `{ line, level, tsUtc }` (empty buffer still sends `{ "line": "" }`).

## Download endpoints (both sides)

`GET /api/logs/download?from=&to=&level=&q=&qnot=&re=&ci=&levels=` streams every matching entry rendered canonically
(`[ISO ms] [level] message`, LF endings) chronologically as a `text/plain` attachment — ring lines merge in deduped exactly like the
filtered view, over `LogFileReader.Enumerate` lazily under the byte budget. `sort`/`limit`/`cursor` are paging and ignored here.
The stream stops at **~64 MiB** with a final `[truncated at 64 MiB]` marker line. Attachment names: `idnet-client-<yyyyMMdd'T'HHmmss'Z'>.log`
(client) / `server-logs-<stamp>.log` (server). Auth and param validation identical to the query route; errors before streaming answer plain
`{ error }` JSON. In the admin UI the download button carries the console's last committed filters via an authorized fetch-blob → object-URL click
(a plain link cannot send the Bearer header); on the client no button wires it yet — the Live tab's `.log` download stays a local buffer dump.

## Web-UI tools — shared LogConsole (`src/IdNet.WebShared/logconsole/`)

One console component serves **both** SPAs via a `@shared/logconsole` alias wired into each host's tsconfig paths + vite resolve.alias:
`types.ts` (wire shapes mirroring GET /api/logs), `queryState.ts` (control state ↔ URL-hash round-trip, preset-window math, param building —
the control field `exclude` maps to wire name `qnot`), `highlight.ts` (match ranges for `<mark>`s, mirroring the endpoints' text predicate;
invalid regex yields no ranges instead of throwing) and `LogConsole.tsx` (virtualized fixed-height row strip). Each host injects its own auth'd
fetcher plus optional context/follow sources. Behavior contract: searches commit ONLY on submit (button/Enter), mount fires exactly one load,
server error texts show verbatim, `truncated` renders as a flag-only banner. The display is always newest-first (chronological answers are reversed client-side);
committed queries persist to localStorage per host and are written into the URL hash via replaceState (`#/logs?…`, Back/Forward friendly, shareable links).

Controls: level facet checkboxes (all-checked = default sends no `levels`; empty normalizes back to all), contains/exclude inputs, ci + re toggles,
time-preset chips `15m | 1h | 6h | today | custom` (relative chips resolve against fetch-time now in UTC; custom reveals a naive-UTC datetime-local pair),
a search button, and — only where the host supplies a poll source — a **follow** toggle (~2 s interval prepending deduped newer rows, scroll-position anchored so reading position doesn't jump).
With a committed `q`: every match highlights and a `n/m` counter with prev/next buttons cycles matches across loaded pages (Enter / Shift+Enter inside the focused results strip does the same).
Clicking a row opens a pinned detail pane below the list: full message plus ±20 context lines fetched through the host's contextFetcher (second click collapses).
When the last paged answer carried `nextCursor`, a **load older** button appends the next older page (deduped) without disturbing scroll position.

* **Client Logs page** — split into **Live | Search** sub-tabs (active sub mirrored in the store as `#/logs/search`; bare `#/logs` = live; both panels stay mounted, Search lazy-mounts on first visit so entering the app never fires an unasked request). Live is exactly the old buffer view: SSE tail, follow/pause on scroll, substring filter, copy-all + local `.log` download; warn/error rows remain clickable → incident modal of ±50 lines around the clicked line (UTC stamp + level marker per row, prev/next walk loaded warn/error occurrences, deeper file-backed context auto-fetches when clipped, **copy** emits the `from=<ISO>` / `to=<ISO>` block). Search embeds the shared LogConsole against `/api/logs` with no follow source (SSE lives in Live); a plain load hits the frozen legacy `{lines}` endpoint and renders "no matching lines" until filters are set.
* **Server admin SPA Logs tab** — rebuilt on the shared LogConsole (`components/LogsPage.tsx`). The **paste box stays above the controls**: a client copy block or a lone ISO timestamp (±30 min fallback window unchanged) seeds the console's custom window through a remount, filling the fields AND firing one load of that slice. Follow polls newest-first pages (`from=<lastTs>&sort=newest&limit=200`) ~ every 2 s while toggled; the **download .log** button sends the current committed filters to `/api/logs/download` as an authorized blob fetch. Opening the tab still runs one default-view load (newest ~500).

# Dependencies

* Used by: [desktop-client](../../clients/desktop-client.md) (AppLog wiring + Logs page),
  [server](../../server/server.md) / [web-api-contract](../../server/web-api-contract.md) (`/api/logs`, ServerLog in `Program.cs`).
* No third-party logging library — levels, rotation and querying are hand-rolled on `System.Threading.Channels` + plain files by design.

# Examples

```text
$ tail ~/.config/idnet/logs/idnet-20261019.log
[2026-10-19T12:33:05.123Z] [info] idnet-client-linux v… starting on linux
[2026-10-19T12:33:07.401Z] [warn] exit-rules inert: DNS observation not running (…)

$ curl -s -H "Authorization: Bearer $TOKEN" \
    'http://127.0.0.1:8787/api/logs?from=2026-10-19T12:32:55Z&to=2026-10-19T12:34:05Z&level=warn'
{ "entries": [ { "tsUtc": "…", "level": "warn", "message": "[mesh] ! refused …" } ], "truncated": false }

# newest-first page + resume with the returned cursor; download the same filter as a file
$ curl -s -H "Authorization: Bearer $TOKEN" \
    'http://127.0.0.1:8787/api/logs?q=refused&levels=warn,error&sort=newest&limit=200'
{ "entries": [ …newest first… ], "truncated": true, "nextCursor": "MjAyNjEwMTk6MTA0ODU3Ng==" }
$ curl -s -OJ -H "Authorization: Bearer $TOKEN" \
    'http://127.0.0.1:8787/api/logs/download?from=2026-10-19T12:00:00Z&qnot=[diag]'
```

Operator workflow end to end: [incident log analysis](../../guides/incident-log-analysis.md).
