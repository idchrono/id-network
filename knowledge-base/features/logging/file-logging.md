---
type: Component
title: File logging + incident analysis (client & server)
description: Shared async daily-rotated file sink with levels (info/warn/error, UTC line format), wired into the desktop client and the coordination server; per-side GET /api/logs query endpoints and web-UI tools — a clickable ±50-line incident window on the client, a timestamp-window log search in the admin UI.
tags: [logging, observability, web-ui, diagnostics]
status: stable
generated: { by: agent/opencode, at: 2026-10-21T14:35:00Z }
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
    title: Static day-file query reader (inclusive from/to, level floor/exact, ordinal contains, cap 5000)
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
    title: Client GET /api/logs — legacy {lines} vs filtered {entries:[{tsUtc,level,message}]} merged ring+files
  - id: server-api
    resource: src/IdNet.Server/Web/LogsEndpoints.cs
    title: Server GET /api/logs — {entries,truncated}, default newest ~500, filtered cap-5000 query
  - id: client-sse
    resource: src/IdNet.Client.Core/Web/EventsEndpoint.cs
    title: SSE log frame now {line, level, tsUtc}
  - id: logs-page-ui
    resource: src/IdNet.Client.Core/Web/ui/src/pages/LogsPage.tsx
    title: Client Logs page — clickable warn/error rows → incident modal (±50 lines, prev/next, copy block)
  - id: logs-utils-client
    resource: src/IdNet.Client.Core/Web/ui/src/utils.ts
    title: INCIDENT_CONTEXT_LINES=50, effectiveLogLevel, incidentCopyText/incidentFetchRanges helpers
  - id: server-ui-modal
    resource: src/IdNet.Server/Web/ui/src/components/LogsModal.tsx
    title: Admin SPA Logs card — from/to datetime-local (UTC), paste box, level floor + q search, truncated banner

---

# Purpose

Before this feature logs lived only in memory and the journal: a 500-line client ring buffer mirrored to stderr,
and ~30 raw `Console.WriteLine` calls on the server — nothing survived a restart, so post-incident analysis was
impossible. Now **both sides write daily-rotated log files (7-day retention)** through one shared core sink, and
**both web UIs gained incident-analysis tooling**: an operator who sees a warn/error line in the client's Logs page
clicks it, gets the ±50-line context window with UTC timestamps, copies a parseable `from=`/`to=` block, pastes it
into the server admin UI's new Logs card, and reads exactly that time slice of the server's own day files. The wire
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

| side | no params | with any of from/to/level/q | errors |
|---|---|---|---|
| client `GET /api/logs` ([desktop-client.md](../../clients/desktop-client.md)) | legacy `{ lines }` = ring snapshot, byte-for-byte unchanged | `{ entries: [{ tsUtc, level, message }] }` — day-file slices merged with the live ring, deduped on exact (timestamp-ms, level, message), chronological, cap 5000 | `401 {error}`; bad timestamp / unknown level token → `400 {error}` |
| server `GET /api/logs` ([web-api-contract.md](../../server/web-api-contract.md)) | newest ~500: today's file tail + ring, deduped | filtered query over ALL day files via `LogFileReader`, cap 5000; response also carries `{ truncated }` when entries beyond the served window exist (or may) | same shape — loopback admin UI, token-gated like every other route |

Shared parameter contract: `from`/`to` are **inclusive** UTC ISO timestamps (`...Z`; naive values read as UTC),
`level` is a **floor** (`warn` matches warn AND error), `q` an ordinal case-sensitive substring. The client SSE `log` frame grew additively to
`{ line, level, tsUtc }` (empty buffer still sends `{ "line": "" }`).

## Web-UI tools

* **Client Logs page** — rows whose effective level is warn/error (`level` token from the SSE frame when present, else the legacy keyword heuristic) are clickable and keyboard-reachable
  → incident modal of ±50 lines around the clicked line: every row shows its UTC stamp + level marker; prev/next buttons walk loaded warn/error occurrences; a **copy** button emits `from=<ISO>` / `to=<ISO>`, a blank line, then all window lines (exactly what the server UI's paste box parses). When the ±50 is clipped at an edge of loaded history, deeper context is fetched from own `/api/logs?from=`/`&to=`.
* **Server admin SPA Logs card** — `datetime-local` from/to fields read as UTC wall-clock (`Z` appended on send), a paste box accepting the client's copy block OR a single ISO timestamp (then ±30 min fallback window), level select all/info/warn/error ("all" never ships) and substring q; search is manual, opening runs one default-view fetch; `truncated` renders as flag-only wording.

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
```

Operator workflow end to end: [incident log analysis](../../guides/incident-log-analysis.md).
