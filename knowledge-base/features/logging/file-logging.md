---
type: Component
title: Log storage + incident analysis (client & server)
description: Leveled logging (debug < info < warn < error) on a Serilog engine persisting into SQLite — WAL database at <data|config>/idnet.db (logs table, 7-day retention pruned at open and day rollover), level set live from both Web UIs or by --log-level / IDNET_LOG_LEVEL / settings.json (default debug during trial operation, console mirror info+), wired into the desktop clients and the coordination server; per-side GET /api/logs query endpoints (facet filters q/qnot/re/ci/levels, newest-first cursor paging) plus GET /api/logs/download streaming attachments, GET/PUT /api/logs/level, POST /api/logs/clean and GET /api/logs/archive (.log.gz), and one shared LogConsole web component embedded in both SPAs' Logs views alongside the client's clickable ±50-line incident window.
tags: [logging, observability, web-ui, diagnostics]
status: stable
generated: { by: agent/qwen3.8-flash-next, at: 2026-10-31T09:00:00Z }
sources:
  - id: loglevel
    resource: src/IdNet.Core/Logging/LogLevel.cs
    title: LogLevel enum (Debug < Info < Warn < Error)
  - id: logentry
    resource: src/IdNet.Core/Logging/LogEntry.cs
    title: LogEntry record — canonical render `[<ISO-UTC ms>] [<level>] message` + exact round-trip TryParse
  - id: seam
    resource: src/IdNet.Core/Logging/ILogStore.cs
    title: ILogStore storage seam — Write / Query / QueryBackward(LogPageQuery, cursor) / Enumerate / Prune / Bounds / Flush; DefaultMaxEntries = 5000; lives in Core so Client.Core/Droid compile without native libe_sqlite3
  - id: pagequery
    resource: src/IdNet.Core/Logging/LogPageQuery.cs
    title: LogPageQuery options record (window, level floor/exact, levels set, Contains/Exclude, ci, Limit clamped to [1, 5000])
  - id: engine
    resource: src/IdNet.Core/Logging/IdNetLogging.cs
    title: Serilog engine factory CreateStoreLog(store, LoggingLevelSwitch?) → StoreLog (Async 8192, blockWhenFull:false, drop markers) + IDNET_LOG_LEVEL / DefaultLevel=Debug / ConsoleMinimumFor=max(info, level) / ResolveLevel(flag over env) / TryParseLevel / LevelTokens
  - id: storelog
    resource: src/IdNet.Core/Logging/StoreLog.cs
    title: StoreLog facade — Write(LogEntry) never blocks, TotalDroppedLines, `log writer: dropped N line(s)…` warn marker per queue drain, Dispose drains then closes
  - id: store
    resource: src/IdNet.Storage/SqliteLogStore.cs
    title: SQLite log store — WAL/synchronous=NORMAL/busy_timeout 5 s, logs(id,ts_utc,day,level,message)+indexes, RetentionDays=7 prune at open + day rollover, QueryBackward keyset paging behind the frozen opaque cursor, work caps 500 000 rows / ~1000 ms per page
  - id: storage-proj
    resource: src/IdNet.Storage/IdNet.Storage.csproj
    title: IdNet.Storage assembly — Microsoft.Data.Sqlite 10.0.9 + SQLitePCLRaw.bundle_e_sqlite3 3.0.3; referenced only by server/desktop hosts and tests (never Client.Core/Droid); also holds MetricsStore + HostSampleStore
  - id: settings
    resource: src/IdNet.Core/Settings/SettingsStore.cs
    title: SettingsStore — versioned JSON document {version,settings}, atomic tmp+move, Changed event, typed Get/Set, first key "logLevel"; server <data>/settings.json, client <config>/settings.json
  - id: startup-level-server
    resource: src/IdNet.Server/Program.cs
    title: StartupLogLevel.Resolve — flag > env > settings.json > default; present flag/env = hard override for the process; source token served by GET /api/logs/level
  - id: startup-level-client
    resource: src/IdNet.Client.Core/App/StartupLogLevel.cs
    title: Client mirror of the same precedence (+ App/ClientSettings.cs opening <config>/settings.json)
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
    title: Android AppLog — Debug/Info/Warn/Error into a 500-line ring + Serilog logcat sink (tag idnet, priorities d/i/w/e); no store attached, buffer-only by design
  - id: client-cli
    resource: src/IdNet.Client.Core/Cli/CliOptions.cs
    title: Desktop --log-level flag (raw presence kept as StartOptions.LogLevelFlag), IDNET_LOG_LEVEL fallback, default debug; invalid value = usage error
  - id: applog
    resource: src/IdNet.Client.Core/AppLog.cs
    title: Client AppLog — Debug/Info/Warn/Error + MinimumLevel switch shared with the store writer, dual-format ring buffer, stderr mirror info+ (max(info, level)), AttachStore(ILogStore)/DetachStore() desktop-only attach, internal Store handle read by StatsLogApi
  - id: clienthost-attach
    resource: src/IdNet.Client.Core/App/ClientHost.cs
    title: THE attach/detach point for the client store (desktop entry paths only) + settings open + startup level seeding
  - id: host-builds-store
    resource: src/IdNet.Client.Windows/DesktopLogStorage.cs
    title: Each desktop host builds its own SqliteLogStore at <ConfigPaths.Directory>/idnet.db (Linux/Mac Program.cs inline; Windows TryOpen used by both entry points); failure = one Warn line, ring-only
  - id: serverlog
    resource: src/IdNet.Server/Logging/ServerLog.cs
    title: Server logger — Debug/Info/Warn/Error, stdout mirror info+ (max(info, level)) + 500-entry ring; Initialize(dataDir) opens the store at <data>/idnet.db; internal Store handle; LevelSource string
  - id: program-init
    resource: src/IdNet.Server/Program.cs
    title: --log-level / IDNET_LOG_LEVEL resolved before the data dir (bad value = exit 2); SettingsStore.Open(<data>/settings.json) then StartupLogLevel seeds the level before anything logs; every diag sink wired to ServerLog.Debug unconditionally; --verbose / IDNET_VERBOSE accepted and ignored
  - id: coord-server-log
    resource: src/IdNet.Core/Coordination/CoordinationServer.cs
    title: Always-on leveled log channel — per-control-connection lifecycle lines (accept, close incl. `(never registered)`, first-frame-timeout close) + handler-fault Warn; first control-frame read bounded by ctor timeout (null → 30 s, non-positive → no bound); `_diag` telemetry lands at debug
  - id: client-api
    resource: src/IdNet.Client.Core/Web/Api/StatsLogApi.cs
    title: Client GET /api/logs — legacy {lines} vs filtered {entries:[{tsUtc,level,message}]} merged ring+store; additive qnot/re/ci/levels/sort/limit/cursor params + paged newest answers with nextCursor; GET /api/logs/download (~64 MiB cap); GET/PUT /api/logs/level, POST /api/logs/clean, GET /api/logs/archive (.log.gz)
  - id: server-api
    resource: src/IdNet.Server/Web/LogsEndpoints.cs
    title: Server GET /api/logs — {entries,truncated[,nextCursor]}, default newest ~500, filtered query + same additive param set as the client; GET /api/logs/download; GET/PUT /api/logs/level, POST /api/logs/clean, GET /api/logs/archive
  - id: client-sse
    resource: src/IdNet.Client.Core/Web/EventsEndpoint.cs
    title: SSE log frame now {line, level, tsUtc}
  - id: logs-page-ui
    resource: src/IdNet.Client.Core/Web/ui/src/pages/LogsPage.tsx
    title: Client Logs page — Live | Search sub-tabs (#/logs/search); Live keeps SSE tail + clickable warn/error rows → incident modal (±50 lines, prev/next, copy block); Search lazy-mounts the shared LogConsole; management strip — level selector w/ source badge, clean-7-days confirm flow, .log.gz archive download of the committed filters
  - id: server-ui-modal
    resource: src/IdNet.Server/Web/ui/src/components/LogsPage.tsx
    title: Admin SPA Logs tab rebuilt on the shared LogConsole — paste box kept above the controls (copy blocks still land), authorized blob download of the current filters, ~2 s follow poll via sort=newest pages; level selector with `source:` badge + flag/env override warning, #logs-clean preview→confirm→POST flow, #logs-archive .log.gz button
  - id: webshared-logconsole
    resource: src/IdNet.WebShared/logconsole/
    title: Shared console modules (@shared alias wired into BOTH SPAs via tsconfig paths + vite resolve.alias) — types.ts wire shapes, queryState.ts control state + hash round-trip + preset windows, highlight.ts match ranges, LogConsole.tsx virtualized viewer (facets / paging / detail pane / follow toggle)
  - id: paging-tests
    resource: tests/IdNet.Tests/SqliteLogStorePagingTests.cs
    title: QueryBackward contract tests against the store — day-crossing cursors, work-cap resume at row boundaries, filter parity with forward Query

---

# Purpose

Before persistence existed logs lived only in memory and the journal: a 500-line client ring buffer mirrored to
stderr, and raw `Console.WriteLine` calls on the server. A first generation added Serilog **daily files**; plan
sqlite-storage-and-server-dashboard replaced that generation with **SQLite**: both sides now write through one shared
`ILogStore` seam into a WAL database (`<data>/idnet.db` on the server, `<config dir>/idnet.db` on desktop clients),
7-day retention kept, and the whole day-file machinery (`UtcDailyFileSink`, `LogFileReader`) deleted. Android stays
buffer-only by design — `IdNet.Client.Core` and `IdNet.Client.Droid` never reference the storage assembly, so no native
`libe_sqlite3` ever enters the APK. The wire contract of `GET /api/logs` (+ `/download`) did not move a byte; on top
of it both hosts gained realtime level management (`GET/PUT /api/logs/level` persisted through a generic
`SettingsStore`), an explicit clean action (`POST /api/logs/clean`) and a gzip archive download
(`GET /api/logs/archive`).

The operator flow is unchanged: see a warn/error line in the client's Logs page → click it for the ±50-line context
window → copy the parseable `from=`/`to=` block into the server admin UI's Logs tab → refine with facets/filters/preset
windows over paged newest-first queries → download any filtered slice (plain `.log` or gzipped).

# Levels

`debug < info < warn < error` — one ordered `LogLevel` enum on every side; the stored/stored-and-on-wire token is the
lowercase name. What lands where:

| level | used for | store + ring + web UI | stdout/stderr mirror (journald) | Android logcat |
|---|---|---|---|---|
| `debug` | diagnostics: every former `[diag]` channel (MeshNode handshakes/endpoints/stale sessions, the minute `stats:` heartbeat, DNS/DoH, port-forward, local-exit, platform TUN/DNS plumbing, server `_diag`, embedded exit-node bootstrap) | yes while the configured level is `debug` | **never** | `d` |
| `info` | lifecycle: connect/disconnect, mesh up, presence, listeners, banners | yes | yes | `i` |
| `warn` | degradation that self-heals or falls back: retries, refusals, fallbacks, reconnects | yes | yes | `w` |
| `error` | did not happen and will not heal this session: failed connect, failed NAT, unhandled exception | yes | yes | `e` |

* **No `[diag]` prefix, no `ERROR:` text** — severity is the level. Component prefixes stay (`[dns]`, `[exit-node]`,
  `port-forward:`, `udp:`).
* **Effective level precedence** (identical resolver on both sides, `StartupLogLevel.Resolve`): an explicit
  **`--log-level LEVEL` flag** beats env **`IDNET_LOG_LEVEL`**, both beat **settings.json** (`"logLevel"` key), which
  beats the code default **`debug`**. A present flag/env is a **hard override for the whole process**: it wins over any
  later UI change (which still persists, seeding only the next start without them) — the Web UIs show the deciding
  source (`flag | env | settings | default`) and warn when a startup override re-asserts at boot. Tokens are
  case-insensitive; a missing/invalid value in the deciding source falls through like an absent one during resolution,
  while a present-but-invalid CLI flag / env value is still a usage error at startup (exit 2; the server checks before
  touching the data dir). Desktop clients (`CliOptions`) and the server (`Program.cs`) resolve identically
  (`IdNetLogging.ResolveLevel`: flag over env, blank env = unset).
* **Console mirror minimum** = `max(info, effective)` (`IdNetLogging.ConsoleMinimumFor`): debug never reaches
  stdout/stderr, so **journald holds no debug lines** — read them from the Logs UI or the database. `--log-level warn`
  also drops info from the mirror.
* **Repeating debug lines are throttled** (`DiagThrottle`): one line per message kind per **30 s**; the next emitted
  line of that kind carries ` (+N suppressed)`. Covers tun packet-handler / UDP-receive / data-link handler faults,
  DNS handle/malformed/upstream-failed/DoH-forward/SERVFAIL lines, `DohClient` errors and port-forward UDP failures.
* **Per-packet / per-query lines are gone** (they flooded storage at debug): the MeshNode `{type} -> {peer}: direct
  to … / relay via …` route lines, `no such peer in directory`, `no exit nodes in the mesh`, `failed auth/replay`,
  the tun DNS-drop line, the server's `relay dropped — no destination`, and the DNS per-query `-> upstream` /
  `-> <ip>|NXDOMAIN` / `-> DoH` answers. Their counters still count: the client's minute heartbeat reads
  `stats: udp tx=… rx=…[, link tx=… rx=… up|down], peers=…, control=up|down, transport=udp|tcp, drops no-peer=N
  no-exit=N auth-failed=N spoofed=N data-link=N`; the server's minute diag keeps its `dropped=` counters.

## Current stage — trial operation

The project is in **stabilization / trial operation**, so the code default is **`debug`** and debug lines are
written always, on every side, with no flag needed: post-incident analysis gets the full diagnostic trail from the
Logs UIs and the database. The 7-day retention window bounds what this costs on disk (and a one-click clean action plus
the archive download cover the operational ends).

## Switching to `info` (end of trial operation)

An operator decision, no code change involved:

1. At the end of trial operation raise each node to **`info`** — either live from its Web UI Logs view
   (`PUT /api/logs/level`, persists to settings.json, survives restart, no restart needed at all), or by setting
   **`IDNET_LOG_LEVEL=info`** on the deployed unit and restarting it (exact commands in
   [deploy-run](../../guides/deploy-run.md#log-level)). Debug lines stop being written; the console mirror is unchanged
   (it never carried debug). Remember that an env/flag override set anywhere wins over the stored setting at next boot.
2. A later release flips the code default (`IdNetLogging.DefaultLevel`) to `info` — a separate future task; nodes
   that already configured a level keep working unchanged.
3. **Android has no flag, env or persisted setting**: its level only changes with a release that ships a different
   default (its in-app UI can move the switch for the current run like every client — nothing persists).

To debug one node later, flip it back to `debug` from the Logs UI, or start it with `--log-level debug` /
`IDNET_LOG_LEVEL=debug` again.

# Interface

## Core seams (`src/IdNet.Core/Logging/`, namespace `IdNet.Core.Logging`)

* **`LogLevel`** — `Debug < Info < Warn < Error`; the token everywhere user-facing is the lowercase name.
* **`LogEntry`** — immutable `(TimestampUtc, Level, Message)`; timestamps normalize to UTC at construction.
  `Render()` produces the canonical line `[2026-10-19T12:33:05.123Z] [warn] message` (ISO-8601 UTC with ms — fixed
  width, so cross-machine timestamp matching works); `TryParse` reads exactly that form back. This is also the row
  shape of the store and the wire shape of `/api/logs`.
* **`ILogStore`** — THE persistence seam both hosts' API layers code against: `Write(LogEntry)`, forward capped
  `Query(fromUtc?, toUtc?, minLevel?, exactLevel?, contains?, maxEntries = DefaultMaxEntries /*5000*/)`, newest-first
  paged `QueryBackward(LogPageQuery, cursor?) → (Entries, NextCursor, WorkCapped)`, uncapped lazy
  `Enumerate(fromUtc?, toUtc?)` for downloads/archives, `Prune(olderThanUtc) → deleted count`,
  `Bounds() → (Oldest, Newest, Count)`, `Flush()`. Semantics inherited from the frozen day-file contract: inclusive
  UTC windows (any DateTimeKind), ordinal CASE-sensitive substring match, oldest-first results, ties keep write order.
  The interface lives in Core on purpose — `IdNet.Client.Core`/`Droid` compile against it without pulling SQLite;
  only host projects bind an implementation behind it, and Android binds none (ring-only answers).
* **`LogPageQuery`** — paging/filter options record (inclusive window, explicit levels set, `Contains` must match AND
  `Exclude` must not under the ordinal/case-insensitive comparison chosen by `CaseSensitive`, regex mode over the
  message, `Limit` clamped to `[1, 5000]`).
* **Serilog engine** (`Serilog` 4.4 + `Serilog.Sinks.Async` 2.1; code-based config only) —
  `IdNetLogging.CreateStoreLog(store, LoggingLevelSwitch?)` returns a **`StoreLog`** shared by both sides:
  * **`CanonicalLogFormatter`** writes exactly `LogEntry.Render()`; events are built from one literal text token, so
    `{…}` in a message is never parsed as a template.
  * **Async pipeline**: `WriteTo.Async` with an **8192**-event buffer and `blockWhenFull: false` — `Write` never
    blocks; overflow drops are counted and one `[warn] log writer: dropped N line(s)…` marker row lands in the store
    once per queue drain (and on dispose); a failing store write counts as a drop and never escapes.
    `MinimumLevel.ControlledBy(switch)` applies the effective level live — moving the switch changes what the ring AND
    the store keep without any restart.
  * `Dispose` drains what was accepted into the store, then closes; writes after dispose count as drops.

## The SQLite stores (`src/IdNet.Storage/`, namespace `IdNet.Storage`)

One assembly, referenced **only** by `IdNet.Server`, `IdNet.Client.{Linux,Mac,Windows}` and `IdNet.Tests`
(`Microsoft.Data.Sqlite` 10.0.9 + `SQLitePCLRaw.bundle_e_sqlite3` 3.0.3). Every store opens its file with
`journal_mode=WAL` (persists in the header), re-applies `synchronous=NORMAL` + `busy_timeout=5000` on each pooled
connection checkout, creates schema idempotently, and coexists safely with the others on the same database file.

* **`SqliteLogStore`** — table
  `logs(id INTEGER PRIMARY KEY, ts_utc INTEGER NOT NULL, day INTEGER NOT NULL, level INTEGER NOT NULL, message TEXT NOT NULL)`
  with indexes on `(day)`, `(level)`, `(ts_utc)`; `ts_utc` is Unix milliseconds UTC, `day` a derived `yyyyMMdd` int for
  cheap whole-day cutoffs. **Retention: rows strictly older than 7 whole UTC days are deleted at open and once per UTC
  day rollover** (`PruneExpired`, replacing the retired sink's prune; there is no daily size cap anymore — the row
  store plus retention bounds volume). Queries translate the old semantics into SQL (window, level floor/exact/levels,
  ordinal substring); regex stays caller-side exactly as before. `QueryBackward` pages newest-first over a descending
  keyset `(day, id)` while keeping the frozen wire cursor token base64 `<yyyyMMdd>:<offset>` — inside the named day the
  offset reads as an exclusive write-order **row-id cutoff**, so paging stays resumable and opaque on the wire. A page
  stops at `Limit` matches or after **500 000 rows scanned / ~1000 ms** (`WorkCapped = true`, resumable cursor at the
  reached boundary); garbage cursors / IO trouble answer empty pages, never throw.
* **`MetricsStore`** — `traffic_monthly(node_id TEXT, month TEXT, tx, rx, exit_tx, exit_rx INTEGER DEFAULT 0,
  PRIMARY KEY(node_id, month))`; UPSERT-accumulated monthly byte rollups fed by the server's relay tap (see
  [server](../../server/server.md)). Month keys are `"yyyy-MM"` in **server local time**; raw bookkeeping elsewhere
  stays UTC. Never pruned — monthly history is the point.
* **`HostSampleStore`** — `host_samples(ts_utc INTEGER, cpu_pct REAL NULL, ram_used/ram_total/disk_free/disk_total
  INTEGER NULL)` + ts index; every metric column nullable end-to-end (a failed source stores SQL NULL, never a fake
  zero). Pruned to **7 days** by the reporter loop.

## Settings document (`src/IdNet.Core/Settings/SettingsStore.cs`)

Versioned JSON `{ "version": 1, "settings": { … } }` — one file per process: server `<data>/settings.json`, desktop
client `<config dir>/settings.json`. Atomic tmp+move save (repo convention), load-tolerant (missing/corrupt starts
from defaults and moves bad bytes aside as `<path>.corrupt` with a startup Warn), thread-safe for UI writes,
`event Changed(key)`, typed `Get<T>/Set<T>`; unknown keys from other versions round-trip untouched. First well-known
key: **`logLevel`** — stored as the same lowercase token string the flag/env take, hand-editable. Readers do NOT gate
on `version` (evolution is additive).

## Client (`AppLog`, namespace `IdNet.Client`)

* `Debug`/`Info`/`Warn`/`Error(string)` — every call site names its level. `MinimumLevel` is one `LoggingLevelSwitch`
  shared with the store writer: a line below it is dropped from the ring, the database and the SSE `log` frame alike.
* The ring keeps BOTH renderings per line: the byte-identical legacy `HH:mm:ss.fff message` for `Snapshot()` / stderr
  mirror / SSE `line`, and a structured UTC-ms entry for queries — buffer/store entries dedupe identically in
  `/api/logs`. The stderr mirror shows only `max(info, MinimumLevel)`.
* Persistence attaches **only from desktop process entry paths**: each host program builds
  `new SqliteLogStore(Path.Combine(ConfigPaths.Directory, "idnet.db"))` — on Linux `$XDG_CONFIG_HOME/idnet/`,
  defaulting to `~/.config/idnet/idnet.db`; Windows shares one helper (`DesktopLogStorage.TryOpen`) across both entry
  points — and `ClientHost.RunAsync` calls `AppLog.AttachStore(store)`; graceful shutdown calls `DetachStore()`
  (drain + close). Opening failure is never fatal: one Warn line, then ring-only. `AppLog.Store` (internal) is what
  `StatsLogApi` reads; null means ring-only answers — exactly Android's posture. Settings open via
  `ClientSettings.OpenDefault()` → `<config dir>/settings.json`.

## Android (`src/IdNet.Client.Droid/AppLog.cs`)

Its own class, still **buffer-only** (no database): `Debug/Info/Warn/Error` feed a 500-line ring and a Serilog logger
whose only sink is logcat — tag `idnet`, priorities `d`/`i`/`w`/`e` (`adb logcat -s idnet`). The level switch defaults
to `IdNetLogging.DefaultLevel` (debug); there is no flag or env on Android. Since plan android-web-ui-parity the phone
shows the SPA's Logs page like every platform: those lines come from the **shared Client.Core AppLog**, streamed over
the JS bridge as `log` frames — and all `/api/logs*` routes answer on Android too: query/download/archive from the ring
alone (archive = valid gzip of the ring slice), clean reports zero without creating any file, PUT level moves the
switch for the run but persists nothing (no settings store wired). This Droid-side ring (shell/service/platform lines)
reads back via logcat; the old native `LogActivity` panel is deleted.

## Server (`ServerLog`, namespace `IdNet.Server.Logging`)

* Public `Debug/Info/Warn/Error(string)`; every Program.cs log site goes through it while mirroring to **stdout
  byte-identically** for `max(info, effective level)` and up. All diag sinks (CoordinationServer `diag`,
  `PublicAddress` diag, the embedded exit node's `nodeDiag`) are wired to `ServerLog.Debug` **unconditionally**.
  `BackupService`, `EmbeddedExitNode` and `NetworkStore` log through leveled `Action<LogLevel, string>` channels.
  Before `Initialize(dataDir)` calls mirror + buffer only; `Shutdown()` drains the async writer and checkpoints the
  WAL last in teardown.
* `Initialize(dataDir)` opens the shared `SqliteLogStore` at `<data>/idnet.db` — the SAME file the traffic and host
  sample stores use (each with its own connection; WAL makes that safe). The startup banner therefore lands in the
  database too — including the admin-code line, which since plan admin-public-exposure-hardening carries only the mask
  (first 4 chars + `…`).
* Level seeding: `SettingsStore.Open(<data>/settings.json)` then `StartupLogLevel.Resolve(flag, env, settings)` runs
  before anything logs; `MinimumLevel` delegates to the `LoggingLevelSwitch`; `LevelSource` (`flag|env|settings|default`)
  is what `GET /api/logs/level` reports. `--verbose` / `IDNET_VERBOSE` remain deprecated and ignored.
* Per-control-connection lifecycle lines — accept, close with WHY-suffix, no-first-frame timeout close — plus
  handler-fault warnings land at Info/Warn through an always-on leveled channel; per-connection `_diag` telemetry at
  Debug. Live ring ≤500 entries (`Recent()`, internal) backs the default Logs-tab view.
* **Deploy note**: during trial operation the debug telemetry is in `<data>/idnet.db` and the admin Logs tab by
  default — not in the journal. A node raised to `info` keeps none of it; raise it back (UI or env) to diagnose.

## Query endpoints (both sides)

| side | no filter params | filtered (`from`/`to`/`level`/`q`/`qnot`/`re`/`ci`/`levels`) | `sort=newest` (paged) | errors |
|---|---|---|---|---|
| client `GET /api/logs` ([desktop-client.md](../../clients/desktop-client.md)) | legacy `{ lines }` = ring snapshot, byte-for-byte unchanged | `{ entries: [{ tsUtc, level, message }] }` — store slices merged with the live ring, deduped on exact (timestamp-ms, level, message), chronological, Take(`limit`) — **no `truncated` key** (shape frozen from before paging existed) | `{ entries }` newest-first + `truncated` + optional `nextCursor`; first page whose window reaches now merges unflushed ring lines in at the head (shared dedupe key); a detached store answers from the ring alone (Android) | `401 {error}`; bad param → `400 {error}` (table below) |
| server `GET /api/logs` ([web-api-contract.md](../../server/web-api-contract.md)) | newest ~500: latest stored rows tail + ring, deduped, `{ entries, truncated }` (`truncated` when older rows were dropped from the top of that window) | filtered query over the whole retained table via `ILogStore.Query`, earliest-first capped at `limit`; `truncated` true when the store stopped at the cap or the merged set overflowed it | same paged shape/semantics as the client | same shape — loopback admin UI, token/session-gated like every other route |

`sort=newest` is itself the paging switch on both sides. Paged answers carry `nextCursor` only while older content
remains (null omitted), and `truncated = workCapped || nextCursor !== null`. The cursor stays an opaque base64 token —
its internal meaning changed from byte-offset to per-day row-id cutoff without any wire change.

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
| `limit` | integer ≥ 1; values above 5000 **clamp silently**; absent → the store's own cap (`ILogStore.DefaultMaxEntries`) | non-integer or < 1 → `400 bad 'limit' …` |
| `cursor` | opaque base64 token from a previous paged answer (shape `<yyyyMMdd>:<offset>`); shape-validated before any query IO; valid ONLY with `sort=newest` | wrong shape / used without sort=newest → `400 bad 'cursor' …`; well-formed but undecodable cursors read as "empty page" |

## Log management endpoints (both sides, plan sqlite-storage-and-server-dashboard)

Identical shapes and wordings on server and desktop clients (Android answers too — see its section):

* **`GET /api/logs/level`** → `{ level, source }` — effective lowercase token + deciding source: `flag` (--log-level),
  `env` (IDNET_LOG_LEVEL), `settings` (settings.json seed or a previous PUT), `default`.
* **`PUT /api/logs/level`** body `{"level":"debug|info|warn|error"}` — applies immediately through the shared
  `LoggingLevelSwitch` (ring + store follow, no restart), persists the canonical token via `SettingsStore`, flips
  `source` to `"settings"`, answers the GET shape. Bad/missing/malformed body → one unified
  `400 bad 'level' — expected debug|info|warn|error`, nothing changes. A startup flag/env override is NOT undone in
  this process — it re-asserts at next boot; both SPAs warn about exactly that when `source` is `flag`/`env`.
* **`POST /api/logs/clean`** — no body; fixed horizon **7 days**: deletes every entry strictly older than now−7 d
  through `ILogStore.Prune` and reports what WAS deleted: `{ olderThanDays: 7, deleted, oldestUtc?, newestUtc? }`
  (bounds captured before the delete; null/omitted when nothing matched). No store attached → zero answer, never an
  error, no database created. The UI drives it preview-first (a bounded query showing count + oldest doomed line,
  confirm before POSTing).
* **`GET /api/logs/archive?from=&to=`** (+ all `/download` filters) — the download route's content gzipped:
  `application/gzip`, attachment name `logs-<yyyyMMdd'T'HHmmss'Z'>.log.gz`, same canonical rendered lines, same merge
  and ~64 MiB budget marker. Buffered gzip on purpose (the synchronous trailer Kestrel rejects otherwise).

## Download endpoints (both sides)

`GET /api/logs/download?from=&to=&level=&q=&qnot=&re=&ci=&levels=` streams every matching entry rendered canonically
(`[ISO ms] [level] message`, LF endings) chronologically as a `text/plain` attachment — ring lines merge in deduped
exactly like the filtered view, over `ILogStore.Enumerate` lazily under the byte budget. `sort`/`limit`/`cursor` are
paging and ignored here. The stream stops at **~64 MiB** with a final `[truncated at 64 MiB]` marker line. Attachment
names: `idnet-client-<stamp>.log` (client) / `server-logs-<stamp>.log` (server). Auth and param validation identical to
the query route; errors before streaming answer plain `{ error }` JSON. In the admin UI the download button carries the
console's last committed filters via an authorized fetch-blob → object-URL click; the client SPA wires both the archive
(.gz, committed Search filters) and keeps the Live tab's local `.log` buffer dump.

## Web-UI tools — shared LogConsole (`src/IdNet.WebShared/logconsole/`)

One console component serves **both** SPAs via a `@shared/logconsole` alias wired into each host's tsconfig paths +
vite resolve.alias: `types.ts` (wire shapes mirroring GET /api/logs), `queryState.ts` (control state ↔ URL-hash
round-trip, preset-window math, param building — the control field `exclude` maps to wire name `qnot`),
`highlight.ts` (match ranges for `<mark>`s, mirroring the endpoints' text predicate; invalid regex yields no ranges
instead of throwing) and `LogConsole.tsx` (virtualized fixed-height row strip). Each host injects its own auth'd
fetcher plus optional context/follow sources. Behavior contract: searches commit ONLY on submit (button/Enter), mount
fires exactly one load, server error texts show verbatim, `truncated` renders as a flag-only banner. The display is
always newest-first (chronological answers are reversed client-side); committed queries persist to localStorage per
host and are written into the URL hash via replaceState (`#/logs?…`, Back/Forward friendly, shareable links).

Controls: level facet checkboxes `debug | info | warn | error` (all checked by default — debug is shown unless
unchecked; all-checked sends no `levels`; empty normalizes back to all; debug rows render dimmed), contains/exclude
inputs, ci + re toggles, time-preset chips `15m | 1h | 6h | today | custom` (relative chips resolve against fetch-time
now in UTC; custom reveals a naive-UTC datetime-local pair), a search button, and — only where the host supplies a
poll source — a **follow** toggle (~2 s interval prepending deduped newer rows, scroll-position anchored). With a
committed `q`: every match highlights and a `n/m` counter with prev/next buttons cycles matches across loaded pages.
Clicking a row opens a pinned detail pane below the list: full message plus ±20 context lines fetched through the
host's contextFetcher. When the last paged answer carried `nextCursor`, a **load older** button appends the next older
page (deduped) without disturbing scroll position.

* **Client Logs page** — split into **Live | Search** sub-tabs (active sub mirrored in the store as `#/logs/search`;
  bare `#/logs` = live; both panels stay mounted, Search lazy-mounts on first visit). Live is exactly the old buffer
  view: SSE tail (debug lines included, dimmed), follow/pause on scroll, substring filter, copy-all + local `.log`
  download; warn/error rows remain clickable → incident modal of ±50 lines around the clicked line (**copy** emits the
  `from=<ISO>` / `to=<ISO>` block). Search embeds the shared LogConsole against `/api/logs`. A management strip above
  the sub-tabs carries the level selector (`GET` at mount — hidden on hosts too old to answer — PUT on change adopting
  the server answer, `source:` badge `#log-level-source`, flag/env override warning `#log-level-warning`), the clean
  flow (bounded preview query → confirm dialog naming count + oldest doomed line → POST → deleted-count toast) and an
  archive button downloading the committed filters as `idnet-client-<stamp>.log.gz`.
* **Server admin SPA Logs tab** — rebuilt on the shared LogConsole (`components/LogsPage.tsx`). The **paste box stays
  above the controls**: a client copy block or a lone ISO timestamp (±30 min fallback window unchanged) seeds the
  console's custom window through a remount. Follow polls newest-first pages ~ every 2 s while toggled; the
  **download .log** button sends the current committed filters to `/api/logs/download` as an authorized blob fetch. The
  same three management controls live here: level select with source badge + override warning, `#logs-clean`
  (preview→confirm→POST, native confirm like the Backups delete idiom) and `#logs-archive` (.log.gz of the committed
  filters).

# Dependencies

* Used by: [desktop-client](../../clients/desktop-client.md) (AppLog wiring + Logs page),
  [server](../../server/server.md) / [web-api-contract](../../server/web-api-contract.md) (`/api/logs*`, ServerLog in
  `Program.cs`).
* NuGet `Serilog` 4.4.0 + `Serilog.Sinks.Async` 2.1.0 referenced by `IdNet.Core` (flowing transitively to every
  client incl. Android); `Microsoft.Data.Sqlite` 10.0.9 + `SQLitePCLRaw.bundle_e_sqlite3` 3.0.3 referenced ONLY by
  `IdNet.Storage`. `Serilog.Sinks.File` was dropped together with the day-file sink. Single-file self-contained
  publishes carry the native library via `-p:IncludeNativeLibrariesForSelfExtract=true` in all build scripts.
* The canonical line format (`LogEntry.Render`/TryParse round-trip) stays own code; querying moved into
  `SqliteLogStore` behind `ILogStore`.

# Examples

```text
$ curl -s -H "Authorization: Bearer $TOKEN" \
    'http://127.0.0.1:8787/api/logs?from=2026-10-19T12:32:55Z&to=2026-10-19T12:34:05Z&level=warn'
{ "entries": [ { "tsUtc": "…", "level": "warn", "message": "[mesh] ! refused …" } ], "truncated": false }

# newest-first page + resume with the returned cursor
$ curl -s -H "Authorization: Bearer $TOKEN" \
    'http://127.0.0.1:8787/api/logs?q=refused&levels=warn,error&sort=newest&limit=200'
{ "entries": [ …newest first… ], "truncated": true, "nextCursor": "MjAyNjEwMTk6MTA0ODU3Ng==" }

# change the level live (persists to settings.json; a startup flag/env still wins next boot)
$ curl -s -X PUT -H "Authorization: Bearer $TOKEN" -d '{"level":"info"}' \
    'http://127.0.0.1:8787/api/logs/level'
{ "level": "info", "source": "settings" }

# clean everything older than 7 days, then pull an archive of the retained window
$ curl -s -X POST -H "Authorization: Bearer $TOKEN" 'http://127.0.0.1:8787/api/logs/clean'
{ "olderThanDays": 7, "deleted": 4213, "oldestUtc": "2026-10-22T03:11:07.500Z", "newestUtc": "2026-10-23T22:40:19.004Z" }
$ curl -s -OJ -H "Authorization: Bearer $TOKEN" \
    'http://127.0.0.1:8787/api/logs/archive?from=2026-10-25T00:00:00Z&levels=info,warn,error'   # logs-….log.gz

# raw database access on the host (read-only) — every line is one row, canonical render reconstructible
$ sqlite3 /var/lib/idnet/idnet.db \
    "SELECT datetime(ts_utc/1000,'unixepoch')||' ['||CASE level WHEN 0 THEN 'debug' WHEN 1 THEN 'info' WHEN 2 THEN 'warn' ELSE 'error' END||'] '||message FROM logs WHERE day=20261019 AND message LIKE '%refused%' ORDER BY ts_utc;"
```

Operator workflow end to end: [incident log analysis](../../guides/incident-log-analysis.md).
