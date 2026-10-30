---
type: Component
title: File logging + incident analysis (client & server)
description: Leveled logging (debug < info < warn < error) on a Serilog engine — async UTC-dated daily files with 7-day retention and a 256 MiB daily cap, level set by --log-level / IDNET_LOG_LEVEL (default debug during trial operation, console mirror info+), wired into the desktop client and the coordination server; per-side GET /api/logs query endpoints (facet filters q/qnot/re/ci/levels, newest-first cursor paging) plus GET /api/logs/download streaming attachments, and one shared LogConsole web component embedded in both SPAs' Logs views alongside the client's clickable ±50-line incident window.
tags: [logging, observability, web-ui, diagnostics]
status: stable
generated: { by: agent/qwen3.8-flash-next, at: 2026-10-29T22:42:18Z }
sources:
  - id: loglevel
    resource: src/IdNet.Core/Logging/LogLevel.cs
    title: LogLevel enum (Debug < Info < Warn < Error)
  - id: logentry
    resource: src/IdNet.Core/Logging/LogEntry.cs
    title: LogEntry record — canonical render `[<ISO-UTC ms>] [<level>] message` + exact round-trip TryParse
  - id: engine
    resource: src/IdNet.Core/Logging/IdNetLogging.cs
    title: Serilog engine factory CreateDailyFileLog (Async 8192, blockWhenFull:false, LoggingLevelSwitch) + DailyFileLog; IDNET_LOG_LEVEL / DefaultLevel=Debug / ConsoleMinimumFor=max(info, level) / ResolveLevel(flag over env)
  - id: sink
    resource: src/IdNet.Core/Logging/UtcDailyFileSink.cs
    title: Own day-rolling sink over stock Sinks.File — file day from the event's UTC timestamp, 7-day prune at start + rotation, 256 MiB daily cap + marker, dropped-lines marker per drain, open/write failure = counted drop
  - id: formatter
    resource: src/IdNet.Core/Logging/CanonicalLogFormatter.cs
    title: ITextFormatter = exactly LogEntry.Render(); Serilog↔LogLevel mapping; literal-template events (braces never parsed)
  - id: throttle
    resource: src/IdNet.Core/Logging/DiagThrottle.cs
    title: Per-message-kind 30 s throttle for repeating debug lines, ` (+N suppressed)` suffix on the next emitted line
  - id: stats-heartbeat
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: FormatStatsHeartbeat — minute `stats:` line ending in `drops no-peer= no-exit= auth-failed= spoofed= data-link=` (replaces the deleted per-packet drop lines)
  - id: droid-applog
    resource: src/IdNet.Client.Droid/AppLog.cs
    title: Android AppLog — Debug/Info/Warn/Error into a 500-line ring + Serilog logcat sink (tag idnet, priorities d/i/w/e); no file sink
  - id: client-cli
    resource: src/IdNet.Client.Core/Cli/CliOptions.cs
    title: Desktop --log-level flag, IDNET_LOG_LEVEL fallback, default debug; invalid value = usage error
  - id: reader
    resource: src/IdNet.Core/Logging/LogFileReader.cs
    title: Static day-file query reader — forward Query (inclusive window, level floor/exact, ordinal contains, cap 5000), uncapped lazy Enumerate for downloads, reverse ~256 KiB-block QueryBackward with base64 `<yyyyMMdd>:<offset>` cursors + 32 MiB/1000 ms work caps (LogPageQuery options record)
  - id: applog
    resource: src/IdNet.Client.Core/AppLog.cs
    title: Client AppLog — Debug/Info/Warn/Error + MinimumLevel switch shared with the file log, dual-format ring buffer, stderr mirror info+ (max(info, level)), desktop-only file attach
  - id: clienthost-attach
    resource: src/IdNet.Client.Core/App/ClientHost.cs
    title: THE attach/detach point for the client sink (desktop entry paths only)
  - id: serverlog
    resource: src/IdNet.Server/Logging/ServerLog.cs
    title: Server logger — Debug/Info/Warn/Error, stdout mirror info+ (max(info, level)) + 500-entry ring + <data>/logs/server-YYYYMMDD.log
  - id: program-init
    resource: src/IdNet.Server/Program.cs
    title: --log-level / IDNET_LOG_LEVEL resolved before the data dir (bad value = exit 2); ServerLog.Initialize(dataDir) right after --data resolves; every diag sink wired to ServerLog.Debug unconditionally; --verbose / IDNET_VERBOSE accepted and ignored
  - id: coord-server-log
    resource: src/IdNet.Core/Coordination/CoordinationServer.cs
    title: Always-on leveled log channel — per-control-connection lifecycle lines (accept, close incl. `(never registered)`, first-frame-timeout close) + handler-fault Warn; first control-frame read bounded by ctor timeout (null → 30 s, non-positive → no bound); `_diag` telemetry lands at debug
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
the plan log-search-console added the structured search surface, cursor paging and downloads on top. The plan
log-levels-serilog then moved the writer onto **Serilog**, added a fourth level **`debug`** (all former `[diag]`
telemetry), made the level configurable (`--log-level` / `IDNET_LOG_LEVEL`), capped daily file volume and deleted the
per-packet / per-query lines. The wire protocol is untouched; Android stays buffer-only by design (plan
file-logging-incident-analysis).

# Levels

`debug < info < warn < error` — one ordered `LogLevel` enum on every side; the token in files and on the wire is the
lowercase name. What lands where:

| level | used for | files + ring + web UI | stdout/stderr mirror (journald) | Android logcat |
|---|---|---|---|---|
| `debug` | diagnostics: every former `[diag]` channel (MeshNode handshakes/endpoints/stale sessions, the minute `stats:` heartbeat, DNS/DoH, port-forward, local-exit, platform TUN/DNS plumbing, server `_diag`, embedded exit-node bootstrap) | yes while the configured level is `debug` | **never** | `d` |
| `info` | lifecycle: connect/disconnect, mesh up, presence, listeners, banners | yes | yes | `i` |
| `warn` | degradation that self-heals or falls back: retries, refusals, fallbacks, reconnects | yes | yes | `w` |
| `error` | did not happen and will not heal this session: failed connect, failed NAT, unhandled exception | yes | yes | `e` |

* **No `[diag]` prefix, no `ERROR:` text** — severity is the level. Component prefixes stay (`[dns]`, `[exit-node]`,
  `port-forward:`, `udp:`).
* **Configured level** (`--log-level LEVEL` flag, else env `IDNET_LOG_LEVEL`, else the code default **`debug`**;
  tokens case-insensitive): it is the minimum kept in the ring, the day files and the web UI (client SSE included). A
  missing or invalid value in the deciding source is a usage error (exit 2; the server checks it before touching the data
  dir) — a bad env value is ignored only when the flag decides. Desktop clients (`CliOptions`) and the server
  (`Program.cs`) resolve it identically (`IdNetLogging.ResolveLevel`: flag over env, blank env = unset).
* **Console mirror minimum** = `max(info, configured)` (`IdNetLogging.ConsoleMinimumFor`): debug never reaches
  stdout/stderr, so **journald holds no debug lines** — read them from the files or the Logs UI. `--log-level warn`
  also drops info from the mirror.
* **Repeating debug lines are throttled** (`DiagThrottle`): one line per message kind per **30 s**; the next emitted
  line of that kind carries ` (+N suppressed)`. Covers tun packet-handler / UDP-receive / data-link handler faults,
  DNS handle/malformed/upstream-failed/DoH-forward/SERVFAIL lines, `DohClient` errors and port-forward UDP failures.
* **Per-packet / per-query lines are gone** (they flooded files at debug): the MeshNode `{type} -> {peer}: direct
  to … / relay via …` route lines, `no such peer in directory`, `no exit nodes in the mesh`, `failed auth/replay`,
  the tun DNS-drop line, the server's `relay dropped — no destination`, and the DNS per-query `-> upstream` /
  `-> <ip>|NXDOMAIN` / `-> DoH` answers. Their counters still count: the client's minute heartbeat reads
  `stats: udp tx=… rx=…[, link tx=… rx=… up|down], peers=…, control=up|down, transport=udp|tcp, drops no-peer=N
  no-exit=N auth-failed=N spoofed=N data-link=N` (data-link drops moved out of the link part — there is no `drop=`
  there anymore); the server's minute diag keeps its `dropped=` counters.

## Current stage — trial operation

The project is in **stabilization / trial operation**, so the code default is **`debug`** and debug lines are
written always, on every side, with no flag needed: post-incident analysis gets the full diagnostic trail from the
files and the Logs UIs. The 256 MiB daily cap (below) bounds what this costs on disk.

## Switching to `info` (end of trial operation)

An operator decision, no code change involved:

1. At the end of trial operation set **`IDNET_LOG_LEVEL=info`** on each deployed node and restart it — no rebuild
   (server: systemd `Environment=IDNET_LOG_LEVEL=info`; desktop clients: env or `--log-level info` in the service
   arguments — exact commands in [deploy-run](../../guides/deploy-run.md#log-level)). Debug lines stop being written;
   the console mirror is unchanged (it never carried debug).
2. A later release flips the code default (`IdNetLogging.DefaultLevel`) to `info` — a separate future task; nodes
   that already set the env keep working unchanged.
3. **Android has no flag or env**: its level only changes with a release that ships a different default.

To debug one node later, start it with `--log-level debug` (or `IDNET_LOG_LEVEL=debug`) again.

# Interface

## Core (`src/IdNet.Core/Logging/`, namespace `IdNet.Core.Logging`)

* **`LogLevel`** — `Debug < Info < Warn < Error`; the on-disk/on-wire token is the lowercase name.
* **`LogEntry`** — immutable `(TimestampUtc, Level, Message)`; timestamps normalize to UTC at construction.
  `Render()` produces the canonical line `[2026-10-19T12:33:05.123Z] [warn] message` (ISO-8601 UTC with ms — fixed
  width, so cross-machine timestamp matching works); `TryParse` reads exactly that form back and rejects anything
  else as corrupt. Render → parse is an exact round-trip even for empty messages.
* **Serilog engine** (`Serilog` 4.4, `Serilog.Sinks.Async` 2.1, `Serilog.Sinks.File` 7.0; code-based config only) —
  `IdNetLogging.CreateDailyFileLog(dir, prefix, LoggingLevelSwitch?)` returns a `DailyFileLog` (`Write`,
  `TotalDroppedLines`, `TotalCappedLines`, `Dispose`) shared by both sides:
  * **`CanonicalLogFormatter`** writes exactly `LogEntry.Render()` + `\n` (Verbose/Debug → `debug`, Information → `info`,
    Warning → `warn`, Error/Fatal → `error`); events are built from one literal text token, so `{…}` in a message is
    never parsed as a template.
  * **Async pipeline**: `WriteTo.Async` with a **8192**-event buffer and `blockWhenFull: false` — `Write` never blocks;
    overflow drops are counted and one `[warn] log writer: dropped N line(s)…` marker is written once per queue drain (and
    on `Dispose`). `MinimumLevel.ControlledBy(switch)` applies the configured level.
  * **`UtcDailyFileSink`** (own, because the stock rolling sink names files by LOCAL time): the file is
    `<dir>/<prefix>-YYYYMMDD.log` chosen from **each event's UTC timestamp**, one stock Sinks.File sink per day
    (unbuffered — every line hits the disk as written, no BOM, never `_NNN` sequence files). Files older than **7 whole
    days** are pruned at startup and on every rotation (foreign prefixes untouched). A failed open or write is a counted
    drop and the next event retries; IO failure never escapes.
  * **Daily size cap 256 MiB** (`DailySizeCapBytes`): the line that crosses it is still written whole, followed by one
    `[warn] log writer: daily size cap of 256 MiB reached — further lines today go to the live buffer only` marker;
    the rest of that UTC day stays out of the file (counted as capped, not dropped) but still reaches the ring / web
    UI. A file already at the cap when reopened stays capped without a second marker; the next UTC day starts fresh.
  * `Dispose` drains what was accepted, writes the final drop marker, closes; writes after `Dispose` count as drops.
* **`LogFileReader.Query(dir, prefix, fromUtc?, toUtc?, minLevel?, exactLevel?, contains?, maxEntries=5000)`** — static
  query over the day files: inclusive UTC window (only intersecting day files are opened), level floor and/or exact
  level, ordinal case-sensitive substring match; corrupt lines skipped silently, missing directory yields empty. Results chronological, hard cap `DefaultMaxEntries = 5000`.
  Every reader path opens day files with `FileShare.ReadWrite | FileShare.Delete`, so the live file the engine holds open
  is readable on Windows too.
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

* `Debug`/`Info`/`Warn`/`Error(string)` — every call site names its level (the old `Add` is gone). `MinimumLevel`
  (set by `ClientHost` from `--log-level` / `IDNET_LOG_LEVEL` right after parsing) is one `LoggingLevelSwitch` shared
  with the file log: a line below it is dropped from the ring, the file and the SSE `log` frame alike.
* The ring buffer keeps BOTH renderings per line: the byte-identical legacy `HH:mm:ss.fff message` for
  `Snapshot()` / stderr mirror / SSE `line`, and a structured UTC-ms entry for files and queries — so they can never drift,
  and buffer/file entries dedupe identically in `/api/logs`. The stderr mirror (journald for the service) shows only
  `max(info, MinimumLevel)` and up.
* The file log is attached **only from desktop process entry paths** (`ClientHost.RunAsync` calls
  `AttachFileSink()`; graceful shutdown calls `DetachFileSink()`) at `<ConfigPaths.Directory>/logs/idnet-YYYYMMDD.log` — on Linux
  `$XDG_CONFIG_HOME/idnet/logs/`, defaulting to `~/.config/idnet/logs/`.

## Android (`src/IdNet.Client.Droid/AppLog.cs`)

Its own class, still **buffer-only** (no day files): `Debug/Info/Warn/Error` feed a 500-line ring
and a Serilog logger whose only sink is logcat — tag `idnet`, priorities `d`/`i`/`w`/`e` (`adb logcat -s idnet`). The
level switch defaults to `IdNetLogging.DefaultLevel` (debug) and gates ring + logcat; there is no flag or env on
Android. Since plan android-web-ui-parity the phone shows the SPA's Logs page like every platform: those lines come
from the **shared Client.Core AppLog** (Engine/DesktopApp side), streamed over the JS bridge as `log` frames — and
`GET /api/logs` (+ download) answers on Android too, from the ring alone since no log directory exists. This
Droid-side ring (shell/service/platform lines: notification texts, DNS carrier ladder, allowlist bake) reads back via
logcat; the old native `LogActivity` panel is deleted.

## Server (`ServerLog`, namespace `IdNet.Server.Logging`)

* Public `Debug/Info/Warn/Error(string)`; every former `Console.WriteLine` log site in `Program.cs` goes through it while
  mirroring to **stdout byte-identically** for `max(info, configured level)` and up. Lifecycle = Info; refusals/revocations
  and named failure paths are Warn/Error. All diag sinks (CoordinationServer `diag`, `PublicAddress` diag, the embedded
  exit node's `nodeDiag`) are wired to `ServerLog.Debug` **unconditionally**; whether they are kept is the level's call.
  `BackupService` (created = Info, failed run = Error, scheduler retry = Warn), `EmbeddedExitNode` (up/NAT on = Info, NAT
  failure = Error, unavailable/degraded = Warn, identity bootstrap `[exit-node] …` = Debug) and `NetworkStore` (drift
  notice = Warn) log through leveled `Action<LogLevel, string>` channels. Before `Initialize(dataDir)` (called right
  after `--data` resolves) calls mirror + buffer only; `Shutdown()` flushes last in teardown.
* `--log-level LEVEL` / `IDNET_LOG_LEVEL` (default debug). **`--verbose` / `IDNET_VERBOSE` are deprecated and
  ignored** — still accepted so old units start, but nothing reads them; diagnostics follow the level.
* Per-control-connection lifecycle lines — the accept line (`tcp: connection from …`), the close line with its WHY-suffix
  (`(never registered)` / `(data-link node=…)`), and a no-first-frame-within-Ns timeout close — plus handler-fault warnings now land at
  Info/Warn through an always-on leveled channel (plan startup-connect-self-heal task 03): the incident that motivated it
  was undiagnosable precisely because every line sat behind a gate. The per-connection `_diag` telemetry (presence evictions,
  data-link refusals, the minute `dropped=` stats) lands at Debug. Each
  connection's first control-frame read is bounded by a constructor timeout (default **30 s**; non-positive = legacy unbounded) so an
  accepted-but-silent client cannot hold the socket forever — later reads stay unbounded.
* Files: `<data>/logs/server-YYYYMMDD.log`. Live ring ≤500 entries (`Recent()`, internal). **Accepted trade-off:** the startup banner —
  including `psk in use` and the admin-code line — now also lands in the file, which is operator-owned on a loopback admin host. Since plan
  admin-public-exposure-hardening task 01 that admin-code line carries only the mask (first 4 chars + `…`) — the full code never reaches any log file or the journal.
* **Deploy note**: during trial operation the debug telemetry is in `<data>/logs` and the admin Logs tab by default — not in
  the journal. A node switched to `IDNET_LOG_LEVEL=info` no longer keeps it; set `debug` again to diagnose reachability/NAT issues.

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
| `level` | **floor**: `warn` matches warn AND error, `info` excludes debug, `debug` returns everything; tokens case-insensitive | `400 bad 'level' — expected debug\|info\|warn\|error` |
| `levels` | explicit comma set (`debug,info,warn,error` or any subset, e.g. `levels=debug` for diagnostics only), each token trimmed + lowercased; takes precedence over the floor when both present (the floor must still parse); empty segments are invalid | `400 bad 'levels' — expected comma-separated debug\|info\|warn\|error` |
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

Controls: level facet checkboxes `debug | info | warn | error` (all checked by default — debug is shown unless unchecked; all-checked sends no `levels`; empty normalizes back to all; debug rows render dimmed), contains/exclude inputs, ci + re toggles,
time-preset chips `15m | 1h | 6h | today | custom` (relative chips resolve against fetch-time now in UTC; custom reveals a naive-UTC datetime-local pair),
a search button, and — only where the host supplies a poll source — a **follow** toggle (~2 s interval prepending deduped newer rows, scroll-position anchored so reading position doesn't jump).
With a committed `q`: every match highlights and a `n/m` counter with prev/next buttons cycles matches across loaded pages (Enter / Shift+Enter inside the focused results strip does the same).
Clicking a row opens a pinned detail pane below the list: full message plus ±20 context lines fetched through the host's contextFetcher (second click collapses).
When the last paged answer carried `nextCursor`, a **load older** button appends the next older page (deduped) without disturbing scroll position.

* **Client Logs page** — split into **Live | Search** sub-tabs (active sub mirrored in the store as `#/logs/search`; bare `#/logs` = live; both panels stay mounted, Search lazy-mounts on first visit so entering the app never fires an unasked request). Live is exactly the old buffer view: SSE tail (debug lines included, dimmed — an explicit `[debug]` token is never treated as an incident, whatever its text), follow/pause on scroll, substring filter, copy-all + local `.log` download; warn/error rows remain clickable → incident modal of ±50 lines around the clicked line (UTC stamp + level marker per row, prev/next walk loaded warn/error occurrences, deeper file-backed context auto-fetches when clipped, **copy** emits the `from=<ISO>` / `to=<ISO>` block). Search embeds the shared LogConsole against `/api/logs` with no follow source (SSE lives in Live); a plain load hits the frozen legacy `{lines}` endpoint and renders "no matching lines" until filters are set.
* **Server admin SPA Logs tab** — rebuilt on the shared LogConsole (`components/LogsPage.tsx`). The **paste box stays above the controls**: a client copy block or a lone ISO timestamp (±30 min fallback window unchanged) seeds the console's custom window through a remount, filling the fields AND firing one load of that slice. Follow polls newest-first pages (`from=<lastTs>&sort=newest&limit=200`) ~ every 2 s while toggled; the **download .log** button sends the current committed filters to `/api/logs/download` as an authorized blob fetch. Opening the tab still runs one default-view load (newest ~500).

# Dependencies

* Used by: [desktop-client](../../clients/desktop-client.md) (AppLog wiring + Logs page),
  [server](../../server/server.md) / [web-api-contract](../../server/web-api-contract.md) (`/api/logs`, ServerLog in `Program.cs`).
* NuGet `Serilog` 4.4.0, `Serilog.Sinks.Async` 2.1.0, `Serilog.Sinks.File` 7.0.0 (referenced by `IdNet.Core`, flowing transitively to every client incl. Android; no new trim warnings in the self-contained trimmed publish). Day-file naming/pruning/cap (`UtcDailyFileSink`), the line format and querying (`LogFileReader`) stay own code.

# Examples

```text
$ tail ~/.config/idnet/logs/idnet-20261019.log
[2026-10-19T12:33:05.123Z] [info] idnet-client-linux v… starting on linux
[2026-10-19T12:33:07.401Z] [warn] exit-rules inert: DNS observation not running (…)
[2026-10-19T12:34:05.002Z] [debug] stats: udp tx=812 rx=790, peers=3, control=up, transport=udp, drops no-peer=0 no-exit=0 auth-failed=0 spoofed=0 data-link=0

$ curl -s -H "Authorization: Bearer $TOKEN" \
    'http://127.0.0.1:8787/api/logs?from=2026-10-19T12:32:55Z&to=2026-10-19T12:34:05Z&level=warn'
{ "entries": [ { "tsUtc": "…", "level": "warn", "message": "[mesh] ! refused …" } ], "truncated": false }

# newest-first page + resume with the returned cursor; download the same filter as a file
$ curl -s -H "Authorization: Bearer $TOKEN" \
    'http://127.0.0.1:8787/api/logs?q=refused&levels=warn,error&sort=newest&limit=200'
{ "entries": [ …newest first… ], "truncated": true, "nextCursor": "MjAyNjEwMTk6MTA0ODU3Ng==" }
$ curl -s -OJ -H "Authorization: Bearer $TOKEN" \
    'http://127.0.0.1:8787/api/logs/download?from=2026-10-19T12:00:00Z&levels=info,warn,error'   # everything but debug
```

Operator workflow end to end: [incident log analysis](../../guides/incident-log-analysis.md).
