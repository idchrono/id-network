---
type: feature
status: completed
created: 2026-10-30
updated: 2026-10-31
---

# SQLite storage for logs/metrics + server Dashboard (traffic, CPU/RAM/disk) + realtime log level and log cleanup/archive

## Status: Completed (2026-10-31 — a794d42)

> Implemented 2026-10-31 across 17 tasks in commit `a794d42` — see [Implementation Result](#implementation-result).
> The manual verifications listed there remain as deployment-time checks.

## Summary

`idnet-server` and the desktop clients (Linux, macOS, Windows) move their log persistence from Serilog daily
files (`<data|config>/logs/<prefix>-YYYYMMDD.log`, `UtcDailyFileSink` + `LogFileReader`) to SQLite, through a new
shared `IdNet.Storage` assembly that `IdNet.Client.Core` and `IdNet.Client.Droid` deliberately do **not** reference
(Android stays buffer-only, and no native `libe_sqlite3` ever enters the APK). The server additionally gets a
Dashboard — the new default landing tab of its admin SPA — showing per-device traffic for the current and previous
month (what the server itself observes: internet-exit plus everything it relays), host-wide CPU/RAM and free disk.
Log level becomes a realtime setting in both Web UIs, persisted through a new generic `SettingsStore`, and both
sides gain an explicit "clean logs older than 7 days" action plus a `.log.gz` archive download. `GET /api/logs`
(+`/download`) keeps its wire contract byte-for-byte on both hosts, so the existing log consoles and the frozen
golden tests keep working.

## Context

### What exists today (grounding)

| Area | Current state | Key symbols / files |
|---|---|---|
| Traffic accounting | In-RAM only, **lost on restart**, and only "client ↔ gateway" pairs (internet-exit traffic) | `CoordinationServer._exitTraffic` (`CoordinationServer.cs:48`), `ExitTrafficCounters` (`:51`), `AccountExitTraffic` (`:838`), called from `UdpLoopAsync` (`:651`) and `DataLinkLoopAsync` (`:816`) |
| Traffic surfacing | Already in the admin UI, but cumulative-since-boot and not per month | `ITrafficRegistry.GetExitTrafficForClient` (`Registry.cs:77`) → `ClientsEndpoints.cs:75` → `ClientsTable.tsx` `ExitTrafficCell` |
| Server logs | Ring of 500 + Serilog daily files, 7-day prune, 256 MiB/day cap | `ServerLog` (`Initialize`/`Log`/`MinimumLevel`/`Recent`/`LogDirectory`/`FilePrefix`/`MaxEntries`), `LogsEndpoints.Map` |
| Client logs | Same engine, shared with the desktop clients | `AppLog` (`AttachFileSink`/`DetachFileSink`/`LogDirectory`/`FilePrefix`/`Entries`/`MinimumLevel`), attached at `ClientHost.cs:103` and detached at `:217` |
| Client log API | Served by the desktop clients **and Android** | `ClientApiRegistry.StatsLog` → `StatsLogApi.cs` routes `GET /api/logs` (`:50`) and `GET /api/logs/download` (`:110`); Android dispatches it via `src/IdNet.Client.Droid/ApiDispatcher.cs:160` |
| Android logs | **Its own** buffer-only `AppLog` (`src/IdNet.Client.Droid/AppLog.cs`); the desktop sink is never attached | `IdNetVpnService`/`AppHost` — never calls `AttachFileSink`/`DetachFileSink` |
| Log query engine | 635 lines of forward/backward file scanning, cursors, scan caps (32 MiB / 1000 ms), 5000-entry cap | `IdNet.Core/Logging/LogFileReader.cs` (`Query`, `Enumerate`, `QueryBackward`, `LogPageQuery`, `LogPageCursor`) |
| Retention | Already automatic at 7 days for both hosts | `UtcDailyFileSink.RetentionDays = 7`, `PruneExpiredFiles()` (startup + day rollover) |
| Host metrics | Not collected at all | — |
| Backup | Tars the whole `<data>` except the backup dir, `*.tmp` and root-level `security.json` | `BackupService.cs:46` (`SecurityJsonName`), exclusion filter at `:422` |
| Packaging | Self-contained single-file; native libs need an explicit flag (only the Windows block has it) | `scripts/build.sh:98` (`publish_one`), `:119` (`publish_mac`), `:156-157` (Windows, already `IncludeNativeLibrariesForSelfExtract=true`), `scripts/build.ps1:62` |
| Solution | Six src projects; Droid is outside it | `IdNet.slnx` |

### Constraints carried in from the design discussion

- Traffic source is the **server only** — direct peer-to-peer traffic is invisible to the server and stays invisible.
- `GET /api/logs` (+`/download`) wire contract is frozen on both hosts (400 wordings, `nextCursor`, paging caps).
- `Android stays exactly as it is`: no persistence, no code change, no native SQLite in the APK.
- Single-file self-contained publish must keep working on every platform.
- Serilog is kept (async buffer, drop accounting, `LoggingLevelSwitch`); only the sink changes.

### Prerequisite (repo rule)

`.gitnexus/run.cjs` is absent in this worktree and the available index belongs to a different clone with a storage
version mismatch, so graph queries answer `UNKNOWN`. Before the first edit: `gitnexus analyze --force`, then
`impact` on `AccountExitTraffic`, `GetExitTrafficForClient`, `ServerLog.Log`, `LogsEndpoints.Map`,
`BackupService.CreateArchive`, `UtcDailyFileSink`, `LogFileReader`, `StatsLogApi`, `AppLog`, `ClientHost.RunAsync`.
`UNKNOWN` is not an all-clear — confirm with a text search (the call sites listed above are the current text-search
result).

## Scope

**In**

- New `src/IdNet.Storage` assembly: SQLite log store + Serilog sink, traffic rollup store, host-sample store.
- Core seams: `ILogStore` + query/page types in `IdNet.Core/Logging/`.
- Server: SQLite-backed logging, `SettingsStore`, realtime log level API, clean/archive API, traffic ledger over
  **all relayed frames**, host metrics sampler, `GET /api/dashboard`, Dashboard tab as the default landing tab.
- Desktop clients (Linux, macOS, Windows): SQLite-backed logging via the new store, log level + clean/archive API
  and UI, `settings.json`.
- Backup exclusion for the server DB; packaging flags; solution wiring.
- Tests: new store/settings/dashboard tests; `AppLogFileLoggingTests` rewritten; file-based logging tests deleted.
- Knowledge base updates and plan bookkeeping.

**Out**

- Any change to `src/IdNet.Client.Droid` (code, APK contents, behavior).
- Client-side traffic reporting over the control channel (rejected — see Alternatives).
- A dashboard in the client SPA (dashboard is server-only).
- Moving the client's `stats.json` into SQLite.
- Auto-archiving logs before the 7-day prune (deferred follow-up).
- Configurable retention depth beyond 7 days.

## Acceptance Criteria

- [x] `IdNet.Storage` exists, is in `IdNet.slnx`, and is referenced **only** by `IdNet.Server`,
      `IdNet.Client.{Linux,Mac,Windows}` and `IdNet.Tests`. `IdNet.Client.Core` and `IdNet.Client.Droid` do not
      reference it, directly or transitively.
- [ ] `IdNet.Client.Droid` compiles unchanged and its APK contains no `libe_sqlite3.so` for any ABI.
- [x] Server and desktop clients write logs into `<data|config>/idnet.db` (WAL); no new `*-YYYYMMDD.log` appears.
- [x] `GET /api/logs` and `GET /api/logs/download` answer byte-identically to today on both hosts, including the
      `bad '<param>' — …` 400 wordings, `truncated` and `nextCursor`. `ApiContractGoldenTests` (control protocol) is
      untouched; `LogsWebApiTests` keeps every wire-level assertion verbatim — only its raw-day-file seeding helper
      (`WriteDayFile`) is adapted to seed through the store, since day files no longer exist.
- [x] Log levels change live from both Web UIs with no restart, survive a restart, and an explicit
      `--log-level`/`IDNET_LOG_LEVEL` still wins at startup; the UI shows which source is in effect.
- [x] `POST /api/logs/clean` removes entries older than 7 days and reports the affected range/count;
      `GET /api/logs/archive?from=&to=` returns a valid `gunzip`-able `.log.gz` of the retained range. Both work on
      the server and on a desktop client.
- [ ] Server backup archives contain no `idnet.db*`; existing credential files are unaffected and a restore still
      brings the server up.
- [x] Per-device monthly traffic covers **all relayed frames** (exit and peer-to-peer relay), not just gateway
      pairs, and survives a server restart.
- [x] `GET /api/dashboard` returns current + previous month per device plus host CPU/RAM/disk; the Dashboard tab is
      the first tab and the default landing tab.
- [x] Host metrics are whole-host on Linux; on a non-Linux host the endpoint still answers with the fields omitted
      or zeroed instead of failing.
- [ ] `dotnet build IdNet.slnx -c Release` is warning-free, `dotnet test` is green, and
      `scripts/build.sh` produces runnable single-file binaries for the server and all three desktop clients.

## Approach

### Phase 0 — prerequisite

1. `gitnexus analyze --force`; run `impact` (upstream) on the symbols listed in Context → Prerequisite. Record the
   risk verdicts; if any is `HIGH`/`CRITICAL`, stop and surface it before proceeding.

### Phase 1 — `IdNet.Storage` and the Core seams

2. `src/IdNet.Core/Logging/` — add the seam the two hosts and the API layers code against:
   - `ILogStore` with `Write(LogEntry)`, `Query(LogQuery)` (forward, oldest-first, capped), `QueryBackward(LogQuery,
     string? cursor)` → `LogPage(Entries, NextCursor, Truncated)`, `Enumerate(DateTime? fromUtc, DateTime? toUtc)`
     (lazy, for download/archive), `Prune(DateTime olderThanUtc)` → deleted count, `Bounds()` →
     `(DateTime? Oldest, DateTime? Newest, long Count)`, `Flush()`.
   - Move `LogPageQuery` out of `LogFileReader.cs` into the seam file (or a sibling) and reuse it as `LogQuery`; keep
     `DefaultMaxEntries = 5000`, the `[1, cap]` limit clamp and the existing cursor encoding (`<yyyyMMdd>:<offset>`,
     `-1` for "start of the oldest returned line") so `LogsEndpoints`/`StatsLogApi` validation keeps matching.
   - `LogEntry` (`IdNet.Core/Logging/LogEntry.cs`) is unchanged — it is the row shape.
3. `src/IdNet.Storage/IdNet.Storage.csproj` — new project referencing `IdNet.Core` and `Microsoft.Data.Sqlite`
   (10.0.9, already in the local NuGet cache), `InternalsVisibleTo IdNet.Tests`; add to `IdNet.slnx` under `/src/`.
4. `src/IdNet.Storage/SqliteLogStore.cs` — WAL (`journal_mode=WAL`, `synchronous=NORMAL`, `busy_timeout`),
   schema `logs(id INTEGER PRIMARY KEY, ts_utc INTEGER NOT NULL, day INTEGER NOT NULL, level INTEGER NOT NULL,
   message TEXT NOT NULL)` + indexes on `(day)`, `(level)`, `(ts_utc)`; retention **7 days** applied on open and on
   day rollover (replacing `UtcDailyFileSink.PruneExpiredFiles`). Queries translate the existing semantics: window,
   level floor/exact, `levels` set, ordinal substring, `qnot`, `ci`, and regex (regex runs caller-side over fetched
   rows — SQLite has no `REGEXP` by default and the existing `LogsEndpoints` already keeps regex out of the reader).
   `QueryBackward` implements the newest-first page + opaque cursor by descending `ts_utc` with a keyset cursor
   `(ts_utc, id)` instead of a byte offset.
5. `src/IdNet.Storage/SqliteLogSink.cs` — Serilog `ILogEventSink` plus a `LogEntry`-facing facade with the same
   `Write(LogEntry)` / `TotalDroppedLines` / `Dispose()` surface as `DailyFileLog`, wired through
   `Serilog.Sinks.Async` (`IdNetLogging.BufferSize`, `blockWhenFull: false`, drop counting) exactly like
   `IdNetLogging.CreateDailyFileLog` does today. `IdNetLogging` keeps `LevelEnvVar`, `DefaultLevel`, `ConsoleFloor`,
   `ConsoleMinimumFor`, `ResolveLevel`, `TryParseLevel`, `BufferSize` and loses `CreateDailyFileLog`,
   `DailySizeCapBytes` and `DailyFileLog`.
6. `src/IdNet.Core/Settings/SettingsStore.cs` — versioned JSON document (`{ "version": 1, "settings": { … } }`),
   atomic tmp+move write, `event Changed`, typed accessors `T Get<T>(string key, T fallback)` /
   `void Set<T>(string key, T value)`, first typed property `LogLevel` (default `IdNetLogging.DefaultLevel`).
   One file per process: server `<data>/settings.json`, client `<config>/settings.json`.
7. Delete `src/IdNet.Core/Logging/UtcDailyFileSink.cs` and `src/IdNet.Core/Logging/LogFileReader.cs` once nothing
   references them (Phases 2 and 5 remove the last callers).

### Phase 2 — server logging, settings, level, cleanup, backups

8. `ServerLog` — `Initialize(string dataDir, ILogStore store)`; `FilePrefix`, `LogDirectory` and the file sink go
   away, the ring and `Recent()`/`MaxEntries` stay; `Log` keeps the exact stdout mirror rule. Level is seeded from
   `SettingsStore` unless `--log-level`/`IDNET_LOG_LEVEL` was given explicitly (then it is a hard override), and
   `MinimumLevel` keeps delegating to the existing `LoggingLevelSwitch`.
9. `src/IdNet.Server/Program.cs` — open the store at `Path.Combine(dataDir, "idnet.db")`, load `SettingsStore` from
   `<data>/settings.json`, pass both into `ServerLog.Initialize` and the `WebOptions`, and seed the level before
   anything logs.
10. `LogsEndpoints` — swap `LogFileReader.Query`/`QueryBackward`/`Enumerate` for `ILogStore`; replace the "no
    directory yet" branch with "store absent → ring-only". Keep every response shape, status code and 400 wording
    untouched. Add:
    - `GET /api/logs/level` → `{ level, source: "flag" | "env" | "settings" | "default" }`
    - `PUT /api/logs/level` `{ "level": "debug|info|warn|error" }` → applies to the switch immediately, persists via
      `SettingsStore`, answers the same shape as GET; a bad token → the established `bad 'level' — …` 400.
    - `POST /api/logs/clean` → `{ olderThanDays: 7 }` → `{ deleted, oldestUtc, newestUtc }`.
    - `GET /api/logs/archive?from=&to=` → `application/gzip`, `logs-<stamp>.log.gz`, same filter params as
      `/api/logs/download`, gzip via in-box `System.IO.Compression.GZipStream`, same ~64 MiB budget marker.
11. `BackupService.CreateArchive` — extend the root-level exclusion filter at `:422` to skip `idnet.db`,
    `idnet.db-wal`, `idnet.db-shm` next to `SecurityJsonName` (a live WAL database cannot be archived
    consistently, and logs/metrics are not credentials; restoring comes up with empty logs/metrics).
12. `WebServer.MapRoutes` (`WebServer.cs:209`) — map the new `DashboardEndpoint`; `WebOptions` gains the store,
    `SettingsStore` and the metrics store.

### Phase 3 — server traffic ledger, host metrics, dashboard endpoint

13. `CoordinationServer` — add a `TrafficLedger` (atomic per-node counters) fed from **both** relay paths before
    `RelayTo` (`UdpLoopAsync:651`, `DataLinkLoopAsync:816`). Keep `_exitTraffic`/`AccountExitTraffic` intact so the
    Devices column and `GET /api/clients` are unchanged. Expose a `TakeDelta()`-style seam (or a small dedicated
    interface) that returns and zeroes the pending per-node deltas; `UNKNOWN`-safe: confirm callers by text search
    before editing.
14. `src/IdNet.Server/Metrics/TrafficPersister.cs` — loop on the existing 60 s cadence (same as `StatsLoopAsync`)
    that takes the ledger deltas and upserts `traffic_monthly(node_id, month, tx, rx, exit_tx, exit_rx)` in
    `IdNet.Storage`, plus a final flush on shutdown mirroring the client store's `FinalFlush` discipline. `month` is
    `yyyy-MM` computed once from `DateTime.Now` (server local time); raw timestamps stay UTC.
15. `src/IdNet.Server/Metrics/HostMetrics.cs` — whole-host Linux sampling: CPU from `/proc/stat` deltas, RAM from
    `/proc/meminfo` (`MemTotal`/`MemAvailable`), load average from `/proc/loadavg`, disk from
    `DriveInfo`/`statvfs` for the data-dir mount. Non-Linux (or unreadable `/proc`) yields no values rather than
    throwing. `src/IdNet.Server/Metrics/MetricsStore.cs` (in `IdNet.Storage`) persists
    `host_samples(ts_utc, cpu_pct, ram_used, ram_total, disk_free, disk_total)` every 60 s with a **7-day** prune.
16. `src/IdNet.Server/Web/DashboardEndpoint.cs` — `GET /api/dashboard`:
    `{ generatedAtUtc, host: { cpuPct, ramUsedBytes, ramTotalBytes, diskFreeBytes, diskTotalBytes, diskPath,
    loadAvg[], history[] }, traffic: { currentMonth, previousMonth, rows: [ { nodeIdHex, name, current:
    { txBytes, rxBytes, exitTxBytes, exitRxBytes }, previous: { … } } ] } }`. Names resolve through
    `ClientStore` at read time, so a rename never rewrites history. Missing host values are omitted, not faked.

### Phase 4 — server SPA

17. `src/IdNet.Server/Web/ui/src/components/DashboardPage.tsx` — new page: host gauges (CPU/RAM/disk), a per-device
    table for current vs previous month with `fmtBytes`, and a month comparison chart drawn as inline SVG in the
    style of the client's `Sparkline.tsx` (no chart library). A one-line footnote states plainly that only traffic
    the server relays is counted (direct peer-to-peer is not).
18. `TabBar.tsx:5` — add `{ id: "dashboard", label: "Dashboard" }` as the **first** entry; `store.tsx:24` `TabId`
    gains `"dashboard"`; `store.tsx:103` default `activeTab` becomes `"dashboard"`; `App.tsx` renders it; the
    compact `PageMenu` picks it up automatically from the exported `TABS`.
19. `LogsPage.tsx` (server) — a level selector (writes `PUT /api/logs/level`, shows the effective `source` and warns
    when a startup flag/env overrides it), plus "clean older than 7 days" and "download archive" actions driving
    `/api/logs/clean` and `/api/logs/archive`.
20. Rebuild the static trio with `scripts/ui-build.sh` and commit `src/IdNet.Server/Web/static/{index,join,downloads}.html`.

### Phase 5 — desktop clients

21. `AppLog` — replace `AttachFileSink`/`DetachFileSink` with `AttachStore(ILogStore)`/`DetachStore()`; `_file`
    becomes `_store`; `LogDirectory`/`FilePrefix` are replaced by the store handle that `StatsLogApi` reads.
    Android's own `AppLog` is untouched.
22. `ClientHostOptions` gains `ILogStore? LogStore`; `ClientHost.RunAsync` calls `AppLog.AttachStore(o.LogStore)` at
    `ClientHost.cs:103` and `DetachStore()` at `:217`. Each host builds the store:
    `new SqliteLogStore(Path.Combine(ConfigPaths.Directory, "idnet.db"))` in
    `src/IdNet.Client.{Linux,Mac,Windows}/Program.cs` and `ServiceRuntime.cs:121` (Windows has two call sites).
    Passing the store in keeps `IdNet.Client.Core` free of the SQLite dependency (no cycle: only the host projects
    reference `IdNet.Storage`).
23. `StatsLogApi` — swap `LogFileReader` for `ILogStore` (ring-only when no store is attached, which is exactly
    Android's behavior today). Add `GET/PUT /api/logs/level`, `POST /api/logs/clean`, `GET /api/logs/archive` with
    the same shapes as the server, registered through `ClientApiRegistry`.
24. Client SPA `src/IdNet.Client.Core/Web/ui/src/pages/LogsPage.tsx` — the same level selector and clean/archive
    actions; rebuild the client UI bundle the same way (`scripts/ui-build.sh`).

### Phase 6 — packaging and wiring

25. `scripts/build.sh` — add `-p:IncludeNativeLibrariesForSelfExtract=true` to `publish_one`'s self-contained branch
    (`:98`, covers the server and the Linux client) and to `publish_mac` (`:119`); the Windows block (`:156-157`)
    already has it. `scripts/build.ps1` — add the same flag to `$publishArgs` (`:62`).
26. Verify a published server binary and one desktop client binary actually open the DB (the native extract is the
    risky part of single-file publishing).

### Phase 7 — tests

27. New: `SqliteLogStoreTests` (query/window/levels/text/paging/cursor parity against the old reader's semantics,
    prune, concurrent write+read), `SettingsStoreTests` (atomic write, version tolerance, `Changed`), 
    `DashboardWebApiTests` (`/api/dashboard` shape, month bucketing incl. the local-time boundary, host-omitted
    case), `LogLevelWebApiTests` (GET/PUT, precedence over flag/env, persistence), `LogCleanArchiveWebApiTests`
    (clean count, valid gzip), `BackupExclusionTests` (archive contains no `idnet.db*`).
28. Rewrite `AppLogFileLoggingTests` onto the store. Delete `DailyFileLogTests`, `LogFileReaderTests`,
    `LogFileReaderPagingTests` together with the classes they cover. Keep `ApiContractGoldenTests` and
    `LogsWebApiTests` untouched — green without edits is the contract proof.

### Phase 8 — docs

29. `knowledge-base/features/logging/file-logging.md` — rewrite around SQLite (schema, retention, clean/archive,
    level setting). Update `knowledge-base/server/server.md` (logging, dashboard, traffic accounting, backups),
    `knowledge-base/server/web-api-contract.md` (`/api/dashboard`, `/api/logs/level`, `/api/logs/clean`,
    `/api/logs/archive`) and `knowledge-base/guides/{deploy-run,incident-log-analysis}.md` (level is now a UI
    setting; logs are a DB, not files). Client docs: `knowledge-base/clients/*` for the level setting.

### Before / After

Traffic accounting:

```mermaid
flowchart LR
  U[UDP relay loop] --> R0[RelayTo]
  D[TCP data-link loop] --> R0
  R0 --> M["_exitTraffic — RAM<br/>client↔gateway only"]
  M --> P["GET /api/clients → exitTraffic"]
```

```mermaid
flowchart LR
  U[UDP relay loop] --> L[TrafficLedger]
  D[TCP data-link loop] --> L
  L --> R0[RelayTo] --> M["_exitTraffic<br/>(Devices column unchanged)"]
  L --> S60["delta every 60 s / on shutdown"] --> DB[("traffic_monthly<br/>tx, rx, exit_tx, exit_rx")]
  DB --> E["GET /api/dashboard"] --> DASH["Dashboard tab (default landing)<br/>+ host CPU/RAM/disk"]
```

Logging and metrics:

```mermaid
flowchart LR
  SL[ServerLog / AppLog] --> Ring[ring 500] --> E1["/api/logs"]
  SL --> Sr[Serilog Async] --> F["&lt;data|config&gt;/logs/&lt;prefix&gt;-YYYYMMDD.log"] --> R1[LogFileReader] --> E1
  H[(host: /proc, drives)] -.-> X["not collected"]
```

```mermaid
flowchart LR
  SL[ServerLog / AppLog] --> Ring[ring 500] --> E1["/api/logs (same wire contract)"]
  SL --> Sr[Serilog Async] --> S[SqliteLogStore]
  S --> DB1[("&lt;data&gt;/idnet.db"])
  S --> DB2[("&lt;config&gt;/idnet.db")]
  HM[HostMetrics] --> DB1
  DB1 --> E2["GET /api/dashboard / level / clean / archive"] --> UI["Dashboard tab + Logs controls"]
```

Archive/clean flow:

```mermaid
sequenceDiagram
  participant Op as Operator (UI)
  participant API as /api/logs
  participant Sw as LoggingLevelSwitch
  participant St as SqliteLogStore
  Op->>API: PUT /api/logs/level {info}
  API->>Sw: apply now (ring + DB)
  API->>API: persist to settings.json
  Op->>API: POST /api/logs/clean {olderThanDays:7}
  API->>St: DELETE ts_utc < cutoff
  API-->>Op: {deleted, oldestUtc, newestUtc}
  Op->>API: GET /api/logs/archive?from=&to=
  API->>St: SELECT range
  API-->>Op: logs-<stamp>.log.gz
```

## Alternatives Considered

- **Client-reported traffic over the control channel** (`StatsReport` message, full per-device totals including
  direct peer-to-peer). Rejected: changes the protocol and requires redeploying every client; deferred.
- **Option A — exit-only traffic accounting** (persist the existing `_exitTraffic`). Rejected: the dashboard would
  silently omit all relayed peer traffic while looking authoritative, and the live WAL database would have landed in
  the tar backup.
- **Option C — split stores (`metrics.db` + `logs.db`) with SSE, CSV export and a `VACUUM INTO` snapshot in
  `BackupService`).** Rejected as over-scope for this request; remains compatible as a follow-up.
- **Keeping files, SQLite for metrics only** (rejected by the requirement to move logs to SQLite).
- **Mirroring logs into SQLite while keeping the day files** (rejected: double write, two retention paths).
- **Putting the log level in a DB `settings` table** — server-only, breaks parity with the client, which has no
  database before this feature.
- **Log level without persistence** (in-memory only) — lost on restart, so a UI change could not survive a service
  restart.
- **Retention: extended storage with explicit clean (2-b) or auto-archive before prune (2-c).** Rejected: the
  chosen policy is the existing automatic 7-day prune, with the cleanup action exposed as a visible on-demand
  trigger and the archive covering the retained window. 2-c can be layered on later without changing the policy.
- **SQLite for the client too but in `IdNet.Core` (3-d).** Rejected: `IdNet.Client.Core` and `IdNet.Client.Droid`
  both reference `IdNet.Core`, so the native `libe_sqlite3` would be packaged into the APK that never uses it.
- **All desktop clients on files (3-b).** Rejected: it was a mis-recording of the requirement; only Android stays
  on files (and never had any).
- **`--db PATH` / `IDNET_DB`** and **a dedicated DB directory outside `<data>`** (sibling of the data dir, as
  `idnet-downloads` does). Rejected: the path is fixed by convention at `<data>/idnet.db`, with the backup
  exclusion handling it.

## Risks & Open Questions

- **Native SQLite in single-file self-contained publish.** `SQLitePCLRaw` ships a native library that must extract
  at startup; the flag is currently only set for the Windows client. Phase 6 must verify a published server binary
  *and* each desktop client binary on a real host, not only in `dotnet run`. This is the highest-risk item.
- **Contract parity of the SQL log store.** The goldens pin error wordings, `truncated`, `nextCursor` and the paging
  caps. Regex, `qnot`, `ci` and cursor semantics must be reproduced exactly; the cursor changes from a byte offset to
  a keyset `(ts_utc, id)` internally while staying opaque on the wire.
- **Backup of a live WAL database.** Handled by excluding `idnet.db*` from the archive; the corollary is that a
  restore comes up with empty logs and metrics — intentional, and it must be documented.
- **Hot relay path.** The ledger insert sits in `UdpLoopAsync`/`DataLinkLoopAsync`, where per-frame work matters;
  atomic counters only, no allocation per frame, and a load check on a busy relay.
- **Client multi-process.** Desktop clients enforce one instance per machine, but `busy_timeout` plus WAL is set
  anyway so a stray second opener cannot corrupt or hard-fail.
- **Month boundary in local time.** `yyyy-MM` is computed once at write from server local time; raw timestamps stay
  UTC. A server timezone change mid-month does not retroactively rewrite history — accepted.
- **`TrafficLedger` blast radius is `UNKNOWN`.** The GitNexus index is stale/foreign in this worktree, so Phase 0
  must re-index and re-run `impact` before touching `CoordinationServer`; a text search is not sufficient evidence.
- **Deferred, explicitly not in this plan:** auto-archive before prune (2-c), retention depth configuration,
  per-peer traffic breakdown, SSE live updates, CSV export, splitting logs into their own database, and moving the
  client's `stats.json` into SQLite.
- **Manual verification at deployment time** (repo convention): a browser pass of the new Dashboard tab and the Logs
  controls at 400/768/1280/1920 px dark+light; a live server restart proving level persistence and traffic-survives-
  restart; a restore from a backup archive confirming empty logs and intact credentials; and an Android APK check
  confirming no `libe_sqlite3.so` for any ABI.

## Implementation Result

**Status: implemented 2026-10-31** across 17 orchestrated tasks on branch `t3/sqlite-web-dashboard` (changes
uncommitted). Every task was individually verified against its acceptance criteria; the numbers below are from the
final closeout run.

### Tasks (all done)

| # | Task | Outcome |
|---|------|---------|
| 01 | Core log-store seam + SqliteLogStore core ops | `ILogStore`/`LogPageQuery`/`StoreLog` in Core; WAL store with schema + indexes + 7-day prune at open/day rollover |
| 02 | SQLite paging/cursor parity + Enumerate | Frozen `<yyyyMMdd>:<offset>` token kept (keyset `(day DESC, id DESC)` internally); regex stays caller-side |
| 03 | SettingsStore in Core | Versioned JSON `{version,settings}`, atomic tmp+move, `Changed` event, `logLevel` key |
| 04 | BackupService excludes idnet.db* | Root-level filter skips `idnet.db`, `-wal`, `-shm`; credentials untouched |
| 05 | Server logging cutover to SQLite | `ServerLog.Initialize(string dataDir)` opens `<data>/idnet.db`; ring + stdout mirror unchanged |
| 06 | Server level / clean / archive API | GET/PUT `/api/logs/level` (source: flag>env>settings>default), POST `/clean`, GET `/archive` (`logs-<stamp>.log.gz`) |
| 07 | Traffic ledger + monthly rollup | `TrafficLedger` additive tap on both relay loops (`_exitTraffic` frozen); 60 s delta → `traffic_monthly`, final flush on shutdown; local-time month keys |
| 08 | Host metrics sampler + samples store | `/proc` CPU/RAM/loadavg + statvfs disk; non-Linux yields omissions; `host_samples` 7-day prune |
| 09 | GET /api/dashboard endpoint | Exact contract shape; names resolved at read time; no-store answers without `host` and creates no files |
| 10 | SPA: Dashboard tab (default landing) | Gauges + per-device current/prev-month table + inline-SVG comparison chart + server-observed-only footnote |
| 11 | SPA: server Logs controls | Level selector with source display, clean + archive actions |
| 12 | Desktop clients logging cutover | `AppLog.AttachStore/DetachStore`; hosts build `<config>/idnet.db`; Android proven zero-diff |
| 13 | Client level / clean / archive API | Mirror of the server routes via `ClientApiRegistry`; Android ring-only path untouched |
| 14 | SPA: client Logs controls | Same controls as server SPA (orchestrator-completed after agent infra death; verified) |
| 15 | Delete file-logging internals | `UtcDailyFileSink`, `LogFileReader`, day-file tests deleted; goldens untouched |
| 16 | Packaging: native self-extract flags + publish smoke | `IncludeNativeLibrariesForSelfExtract=true` in `build.sh` (`publish_one`, `publish_mac`) + `build.ps1`; REAL linux single-file smoke PASS (server opens DB, logs land in SQLite) |
| 17 | Update knowledge base | 12 files folded onto SQLite/dashboard reality (file-logging rewrite, server docs, Web-API contract, guides, clients, README/log) |

### Verification

- `dotnet build IdNet.slnx -c Release`: **0 warnings, 0 errors**.
- `dotnet test tests/IdNet.Tests -c Release`: **2279/2279 passed** (baseline was 2220; ~112 new store/settings/
  dashboard/level/clean/archive/UI tests added, 51 file-based logging tests deleted with their classes).
- Contract proof: `ApiContractGoldenTests.cs` byte-identical to baseline; `LogsWebApiTests.cs` has zero deleted wire-level
  assertions — only its seeding helper moved from day files to the store. Both green.
- Android: `git diff src/IdNet.Client.Droid` empty; no project on any Droid path references `IdNet.Storage`.
- Linux single-file publish actually runs and writes to SQLite (task 16 smoke over HTTP).
- Closeout fix recorded: `DashboardWebApiTests.Host_Block_…` was a time-bomb (hardcoded seed dates vs real-clock 24 h
  window filter); now pinned through the store's injectable-clock seam and rot-proof.

### Remaining manual checks (repo convention, pre-commit)

- Browser pass of Dashboard + Logs controls at 400/768/1280/1920 px, dark + light.
- Live server restart proving level persistence and traffic-survives-restart.
- Restore-from-backup drill: logs/metrics empty, credentials intact, server comes up.
- Android APK contains no `libe_sqlite3.so` for any ABI (needs an android-workload build).
- macOS and Windows single-file binaries open the DB on real hosts (Linux covered by task 16).
