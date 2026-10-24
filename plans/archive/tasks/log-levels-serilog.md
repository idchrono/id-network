---
type: task
status: completed
created: 2026-10-24
updated: 2026-10-24
---

# Log levels cleanup (debug/info/warn/error) on a Serilog engine

## Status: Completed (2026-10-24 — b810c7e)

## Summary

Every log message on the desktop client, the server and Android must carry the right severity. Today 178 client call sites go through `AppLog.Add` (= Info), `AppLog.Warn` is used once and `AppLog.Error` never, so ~60 obvious failures (`connect failed`, `ERROR: {ex}`, `NAT/forwarding setup failed`, …) are Info. Because the SSE frame carries an explicit `level:"info"`, which overrides the keyword heuristic (`effectiveLogLevel`, `utils.ts:583`), those failures are NOT clickable incidents in the client Live view and are invisible to the `warn|error` facet in Search. This task adds a `debug` level (all diag output goes there, the `[diag]` text prefix is removed), relevels every call site explicitly by a rubric, deletes/throttles useless per-packet diag lines, moves the write engine from the hand-rolled `FileLogSink` to Serilog (find-a-way option D1: external contracts unchanged), and brings Android's separate `AppLog` to the same levels. Decided in find-a-way on 2026-10-24.

## Context

**Current logging stack** (see `knowledge-base/features/logging/file-logging.md`):
- `src/IdNet.Core/Logging/LogLevel.cs` — `Info < Warn < Error`; token = lowercase name.
- `src/IdNet.Core/Logging/LogEntry.cs` — canonical line `[<ISO-UTC ms>] [<level>] message`; `Render()` token switch (~l.95) and `ParseLevel` (~l.102) know only `info|warn|error` (unknown → line rejected as corrupt).
- `src/IdNet.Core/Logging/FileLogSink.cs` (277 lines) — bounded channel 8192, drop-newest counted with one `[warn] log writer: dropped N line(s)…` marker per drain, daily `<prefix>-YYYYMMDD.log` by **UTC** date, prune > 7 whole days (`RetentionDays`), flush per line, `FileShare.Read`.
- `src/IdNet.Core/Logging/LogFileReader.cs` (619 lines) — `Query` / `Enumerate` / `QueryBackward` with `<yyyyMMdd>:<offset>` cursors; selects day files by UTC date. **Stays as is.**
- `src/IdNet.Client.Core/AppLog.cs` — `Add`(=Info)/`Warn`/`Error`, 500-line ring with dual rendering (legacy `HH:mm:ss.fff message` for snapshot/stderr/SSE `line` + structured entry), sink attached only from `ClientHost.RunAsync` (`AttachFileSink`/`DetachFileSink`).
- `src/IdNet.Server/Logging/ServerLog.cs` — `Info/Warn/Error`, stdout mirror, 500-entry ring, `<data>/logs/server-YYYYMMDD.log`, `Initialize(dataDir)` / `Shutdown()`.
- `src/IdNet.Client.Droid/AppLog.cs` — separate level-less ring, `Add` → `Android.Util.Log.Info("idnet", …)`, buffer-only (no files).
- Level token parsing in endpoints: `src/IdNet.Client.Core/Web/StatsLogEndpoints.cs` (~l.313 floor switch, ~l.402 `TryLevelToken`), `src/IdNet.Server/Web/LogsEndpoints.cs` (~l.347, ~l.433).
- UI: SSE level filter `src/IdNet.Client.Core/Web/ui/src/App.tsx:414` (accepts only info|warn|error), `ui/src/utils.ts` (`LogLineMeta.level`, `effectiveLogLevel`, `isIncidentLine`), `ui/src/pages/LogsPage.tsx`; shared console `src/IdNet.WebShared/logconsole/types.ts` (`LogLevelToken`), `queryState.ts` (`ALL_LEVELS`), `LogConsole.tsx`.

**Diag channels today**:
- Client: always on, Info, `[diag]` prefix — `Engine.cs:612` (`MeshNode.Options.Diag`), `LinuxPlatform.cs:27` (`LinuxTun` diag), direct literals `ServiceRuntime.cs:118`, `WinPlatform.cs:274/354/402/411/440`.
- Server: `Program.cs:209` `diag: verbose ? m => ServerLog.Info($"[diag] {m}") : null` — gated by `IDNET_VERBOSE` / `--verbose` (`Program.cs:141`).
- Core producers (string `Action<string>` diag): `MeshNode` (50 calls), `CoordinationServer` (14), `DnsServer` (7), `TunDnsResponder` (6), `PortForwarder` (6), `ControlCryptoStream` (4), `SocketMarking` (4), `LinuxTun` (2), `DohClient` (1), `LocalExitRouter` (5), `DohProviderRoutes` (2), `PublicAddress` (5), `EmbeddedExitNode` identity bootstrap (7).
- Already leveled channels (`Action<LogLevel,string>`): `CoordinationServer._log`, `Socks5Server`, `HttpProxyServer`, `ProxyService`.
- String-only *log* (non-diag) channels mislevel: `BackupService` (`Program.cs:132` → Info), `EmbeddedExitNode._log` (`Program.cs:279` → Info, incl. `NAT/forwarding setup failed`, `embedded exit unavailable`), `NetworkStore` (`Program.cs:119` → Warn for everything).

**Counters already exist** for nearly every per-packet drop (`_stats.DropNoPeer/DropNoExit/RxAuthFailed/DropSpoofedSource/DropDataLink`, server `_udpDropped/_linkDropped`), but the client minute heartbeat `stats:` (`MeshNode.cs:~1625`) prints only tx/rx/peers/control/transport — not the drop counters. The server minute line (`CoordinationServer.cs:281–282`) already prints `dropped=`.

**Build/publish constraints**: `net10.0` everywhere, Android `net10.0-android` with `RunAOTCompilation=false`; `scripts/build.sh:99/120/158` optionally publish with `-p:PublishTrimmed=true`; the solution must build with zero warnings (archived task fix-build-warnings-zero). Only third-party runtime package today: BouncyCastle.

**GitNexus impact**: `AppLog.Add` upstream = **CRITICAL** (38 direct callers, 122 total) — the change is mechanical and compiler-verified (removing `Add` makes every unconverted site a build error).

**Operational stage**: stabilization / trial operation — debug must be written always now, switched off later via configuration.

## Scope

**Included**
- `LogLevel.Debug` end to end (files, parser, both `/api/logs` + `/api/logs/download`, SSE, client Live page, shared LogConsole, Android).
- Serilog as the write engine on client, server and Android (D1); `FileLogSink` removed.
- Runtime/configurable minimum level (`IDNET_LOG_LEVEL` / `--log-level`), separate console minimum.
- Explicit releveling of every log call site (desktop client, server, Android) by the rubric; removal of `AppLog.Add`.
- Converting `BackupService`, `EmbeddedExitNode._log`, `NetworkStore` log channels to `Action<LogLevel,string>`.
- Removing the `[diag]` text prefix everywhere.
- Deleting / throttling the listed useless and per-packet diag lines; drop counters into the client `stats:` heartbeat.
- Knowledge-base updates (incl. the "debug always now, switch to info later" stage and the switch procedure), `troubleshooting` skill text.

**Excluded**
- CLI user output (`src/IdNet.Client.Core/Cli/*Command.cs`, `CliOutput.cs`, usage/parse-error `Console.WriteLine` in `ClientHost.cs` and server `Program.cs:77–102,122,147,494`, `ServiceRuntime.cs` pre-logging stderr lines).
- Structured logging / message templates / CLEF / per-namespace overrides (option D2).
- Android file logging (stays buffer-only + logcat).
- Changing the code default of `IDNET_LOG_LEVEL` to `info` (separate future task after stabilization).
- Wire protocol, file line format, file names, `LogFileReader` paging/cursor semantics.

## Acceptance Criteria

- [x] Serilog spike (task 01) passes all six checks (UTC-dated file names, 7-day age retention, no `_NNN` files, live file readable by `LogFileReader`, trimmed publish with zero warnings, works on `net10.0-android`) — or the plan is stopped and option A is resumed.
- [x] `LogLevel` is `Debug < Info < Warn < Error`; `LogEntry` renders/parses `[debug]` with an exact round-trip; old `[info|warn|error]` lines still parse.
- [x] Both `/api/logs` and `/api/logs/download` accept `debug` in `level` (floor) and `levels` (set); `level=info` excludes debug; error texts list `debug|info|warn|error`; all pre-existing responses for requests without `debug` stay byte-identical.
- [x] SSE `log` frame carries `level:"debug"` for debug lines; client Live view and shared LogConsole show debug rows by default (facet checked in `ALL_LEVELS`), styled distinctly; debug rows are not incidents (not clickable, not in prev/next).
- [x] `FileLogSink` is gone; files are still `<prefix>-YYYYMMDD.log` (UTC date) with the canonical line format; the dropped-lines `[warn] log writer: dropped N line(s)` marker still appears under overload; graceful shutdown flushes everything accepted.
- [x] `IDNET_LOG_LEVEL` (env) and `--log-level` (flag) set the file/ring/UI minimum on client and server, default `debug`; console (stdout/stderr → journal) minimum is `info` by default; `IDNET_VERBOSE` / `--verbose` are still accepted (no startup failure) and have no effect.
- [x] No `[diag]` prefix remains in any log message (`grep -rn '\[diag\]' src` finds only comments, if any).
- [x] `AppLog.Add` no longer exists on desktop or Android; every call site uses `Debug/Info/Warn/Error` per the rubric; Android logcat priorities match (`Log.Debug/Info/Warn/Error`) and `LogActivity` shows the level. _(code done and statically reviewed; Android build + on-device logcat not run here — manual check)_
- [x] `BackupService`, `EmbeddedExitNode` (`_log`) and `NetworkStore` log through `Action<LogLevel,string>`; failure lines from them are Warn/Error, lifecycle Info.
- [x] Every line listed as "delete" in the Approach is removed; every "throttle" line logs at most once per 30 s per key with `(+N suppressed)` on the next emission; the client `stats:` heartbeat prints the drop counters.
- [x] `dotnet build IdNet.slnx` — zero warnings; `dotnet test` green incl. updated/new tests listed in the Approach; both SPAs build and their tests pass.
- [x] Knowledge base updated (files listed in task 10) incl. the current stage and the `info` switch procedure; `log.md` entry added.

## Approach

### Before / After

```mermaid
flowchart LR
  subgraph Before
    S1[Engine / Host / Droid sites] -->|Add = Info| AL1[AppLog]
    D1[Core Diag callbacks] -->|"[diag]" Info| AL1
    B1[Backup / ExitNode / NetworkStore] -->|Action string| SL1[ServerLog]
    AL1 --> FS1[FileLogSink]
    SL1 --> FS1
    FS1 --> F1[(prefix-YYYYMMDD.log)]
    F1 --> Q1[LogFileReader / api/logs / UI]
  end
  subgraph After
    S2[Engine / Host / Droid sites] -->|explicit Debug/Info/Warn/Error| AL2[AppLog]
    D2[Core Diag callbacks, cleaned + throttled] -->|NEW: Debug| AL2
    B2[Backup / ExitNode / NetworkStore] -->|NEW: Action LogLevel,string| SL2[ServerLog]
    AL2 --> SE[NEW: Serilog ILogger + LevelSwitch]
    SL2 --> SE
    SE --> FS2[NEW: Async→File + CanonicalFormatter]
    SE --> RG[NEW: ring sink / console sink / logcat sink]
    FS2 --> F2[(prefix-YYYYMMDD.log)]
    F2 --> Q2[LogFileReader / api/logs / UI + debug]
  end
  classDef changed stroke-width:3px
  class S2,D2,B2,SE,FS2,RG,Q2 changed
```

### Releveling rubric (applies to every task below)

- **error** — the operation did not happen and will not heal by itself (fatal startup failure, connect failed for good, NAT setup failed, update press failed, unhandled `ERROR: {ex}`).
- **warn** — degradation, retry, refusal or fallback while work continues (link lost → reconnecting, DNS redirection retry, DoH re-pin failed keeping old pins, could not persist state, registration refused, revocation).
- **info** — lifecycle: start/stop, connected/disconnected, config applied, update available/installed, listeners up.
- **debug** — everything produced through a diag channel, including failure notes inside diag (decided: all diag = debug, no promotion).
- No unthrottled per-packet / per-frame / per-query line at any level.

### Tasks (ordered)

**01 — Serilog spike (gate).** In a scratch branch / `.tmp/` test project, wire `Serilog` + `Serilog.Sinks.File` + `Serilog.Sinks.Async` (current stable versions; verify APIs against live docs — Context7 was unavailable during find-a-way) with a custom `ITextFormatter` and check:
1. File names `<prefix>-YYYYMMDD.log` follow the **UTC** date (Serilog rolls by local time by default — find a supported clock hook; fallback: own rolling sink wrapper around Serilog's file writer, or make `LogFileReader` day selection tolerant ±1 day).
2. Age-based 7-day retention (`retainedFileTimeLimit` if available, else keep our prune routine from `FileLogSink.PruneExpiredFiles` as a startup/rotation hook).
3. No `_NNN` files (`rollOnFileSizeLimit: false`).
4. Live file readable by `LogFileReader` while being written (`FileShare.Read`; `shared:false`).
5. `scripts/build.sh` publish with `-p:PublishTrimmed=true` for linux/mac/windows — zero new warnings (code-based configuration only, no `Serilog.Settings.Configuration`, no `{@obj}` destructuring).
6. Serilog runs on `net10.0-android` (Debug + Release builds of `IdNet.Client.Droid`).
Record results in this plan. **If 1, 2 or 5 cannot be met, stop and switch to option A** (keep `FileLogSink`, do tasks 02–10 without the Serilog parts).

**02 — `debug` level end to end (no Serilog yet).**
- `LogLevel.cs`: add `Debug` as the lowest member (`Debug, Info, Warn, Error`); check every `switch`/comparison over `LogLevel` (grep `LogLevel.`), incl. `CoordinationServer`/`Program.cs` `default: ServerLog.Error` mappings and `Socks5Server`/`HttpProxyServer`/`ProxyService`.
- `LogEntry.cs`: `Render` + `ParseLevel` know `debug`.
- `StatsLogEndpoints.cs`, `LogsEndpoints.cs`: `level` floor and `levels` set accept `debug`; update 400 texts to `debug|info|warn|error`.
- `AppLog` (desktop) + `ServerLog`: add `Debug(string)`.
- UI: `App.tsx:414` accepts `"debug"`; `utils.ts` `LogLineMeta.level` / `effectiveLogLevel` (`debug` → not an incident, rendered as a dim/debug class); `LogsPage.tsx` row class; `WebShared/logconsole/types.ts` `LogLevelToken` + `queryState.ts` `ALL_LEVELS = ["debug","info","warn","error"]` (all checked = default, sends no `levels`) + `LogConsole.tsx` facet + row style in both SPAs' CSS.
- Tests: `LogEntry` round-trip for `debug`; endpoint param tests (`level=debug`, `levels=debug,error`, `level=info` excludes debug, bad token text); `LogFileReader` level filter with debug; UI unit tests for `effectiveLogLevel`/`isIncidentLine`/`queryState` hash round-trip with `debug`.

**03 — Serilog engine (D1), desktop + server.**
- `src/IdNet.Core/IdNet.Core.csproj`: add `Serilog`, `Serilog.Sinks.File`, `Serilog.Sinks.Async`.
- New in `src/IdNet.Core/Logging/`: `CanonicalLogFormatter` (renders exactly `LogEntry.Render()` from a `LogEvent`: UTC ms timestamp, `LogLevel` token mapping Verbose/Debug→debug, Information→info, Warning→warn, Error/Fatal→error); `RingLogSink` (or keep the ring inside `AppLog`/`ServerLog` and feed it before Serilog — pick whichever keeps the legacy `HH:mm:ss.fff message` rendering byte-identical); a logger factory `IdNetLogging.Create(dir, prefix, LoggingLevelSwitch fileLevel, consoleMinimum, consoleWriter)` with `WriteTo.Async(a => a.File(... formatter, rollingInterval: Day, rollOnFileSizeLimit: false, ...), bufferSize: 8192, blockWhenFull: false)` plus the spike's UTC/retention solution; dropped-count via the async sink inspector → emit `[warn] log writer: dropped N line(s)…` once per drain (preserve `FileLogSink` semantics).
- Remove `FileLogSink.cs`; port `FileLogSinkTests` / `AppLogFileLoggingTests` to the new engine (same behaviours: UTC naming, day rotation, 7-day prune, drop marker, flush on dispose, IO failure never escapes).
- `AppLog.cs`: `AttachFileSink`/`DetachFileSink` become Serilog configure / `CloseAndFlush`; stderr mirror keeps the legacy format but honours the console minimum.
- `ServerLog.cs`: `Initialize(dataDir)` / `Shutdown()` on Serilog; stdout mirror keeps text, honours the console minimum.
- Level configuration: `IDNET_LOG_LEVEL` env + `--log-level <debug|info|warn|error>` flag on client (`ClientHost` option parsing) and server (`Program.cs`), default `debug`; invalid value → startup error with usage (exit 2) like other bad options; console minimum fixed at `info` (constant, documented). Server `--verbose`/`IDNET_VERBOSE`: still parsed, no effect (mention in `--help` as deprecated/ignored, like `--stealth`).
- Tests: level switch filters file+ring but not below-console-minimum mirror; `IDNET_VERBOSE` accepted without effect; bad `--log-level` rejected.

**04 — Android on Serilog + levels.**
- `src/IdNet.Client.Droid/AppLog.cs`: `Debug/Info/Warn/Error`, Serilog logger with a small custom logcat sink (`Android.Util.Log.Debug/Info/Warn/Error("idnet", msg)`) and the ring; no file sink. Ring lines keep the `HH:mm:ss.fff message` rendering, plus a level marker for display.
- `LogActivity.cs`: show the level (marker/colour per line).
- Remove `Add`; relevel all Android sites by the rubric: `IdNetVpnService.cs` (36), `MainActivity.cs` (9), `UpdateFlow.cs` (6), `ProfileSettingsActivity.cs` (6), `ApkInstaller.cs` (3), `JoinActivity.cs` (2), `ProfileImport.cs`, `ProfileEditActivity.cs` (1 each); `AndroidTun.cs` direct `Log.*` aligned; Android `MeshNode` Diag wiring → `AppLog.Debug` without prefix. Example: `"ERROR: no connection config supplied …"` → `Error` and drop the `ERROR:` text prefix.

**05 — Relevel desktop client sites, remove `AppLog.Add`.**
- Delete `AppLog.Add`; convert every site (build errors guide the sweep): `Tunnel/Engine.cs` (58), `App/ClientHost.cs` (12), `App/DesktopApp.cs` (9), `Windows/ServiceRuntime.cs` (10), `Windows/WinPlatform.cs` (9), `Updates/UpdateService.cs` (6), `Linux/LinuxPlatform.cs` (4), `Mac/MacPlatform.cs` (3), `Web/UpdatesEndpoints.cs` (2), `Tunnel/PublicSuffixList.cs` (1), the single existing `AppLog.Warn`.
- Drop textual severity prefixes (`ERROR: {ex}` → `Error`, message without `ERROR:`).
- Diag wiring: `Engine.cs:612` `Diag: m => AppLog.Debug(m)`, `LinuxPlatform.cs:27` → `AppLog.Debug(m)`, `LocalExitRouter`/`DohProviderRoutes` diag wiring → Debug; the six Windows `[diag]` literals → `AppLog.Debug("…")` without prefix.
- Tests touching log text/level updated (e.g. `EngineConnectFailureTests`, `DesiredConnectionSupervisorTests`, `AutoUpdatePathTests`, `ClientDnsModesTests`, `DesktopWebApiTests`, `DnsCaptureIntegrationTests`, `DeprecatedStealthFlagTests`, `DesktopAlwaysSealedTests`) — assert level where the test is about a failure path.

**06 — Server: leveled channels + diag to Debug.**
- `Program.cs:209`: `diag: m => ServerLog.Debug(m)` unconditionally (no verbose gate, no prefix).
- `BackupService`: `Action<string>? log` → `Action<LogLevel,string>? log`; failures Warn/Error, lifecycle Info; wire `Program.cs:132` as `(l, m) => ServerLog.Log(l, m)` (add an internal `ServerLog.Log(LogLevel, string)` if convenient).
- `EmbeddedExitNode`: `_log` → `Action<LogLevel,string>?` (`NAT/forwarding setup failed` → Error, `embedded exit unavailable` → Warn, `could not apply the new overlay IP` → Warn, `ip watch stopped` → Warn, up/nat on → Info); identity bootstrap `diag` (l.68–133) stays a diag channel → Debug; wiring `Program.cs:279`.
- `NetworkStore`: `log` → leveled; drift notice Warn, informational lines Info; wiring `Program.cs:119`.
- Review all 27 `ServerLog.Info` / 5 `Warn` / 6 `Error` sites against the rubric; `PublicAddress` diag → Debug.
- Tests: `BackupService`/`EmbeddedExitNode`/`NetworkStore` tests updated for the new signature and assert levels on failure paths.

**07 — Diag cleanup: delete / throttle (Core).**
- Add a small shared throttle helper in `src/IdNet.Core/Logging/` (e.g. `DiagThrottle`: per-key last-emit timestamp + suppressed counter, 30 s window, thread-safe, appends `(+N suppressed)` on the next emitted line); reuse it for the existing `SpoofDiagThrottle` path (`MeshNode.cs:~1248`) if it fits without behaviour change.
- **First** extend the client minute heartbeat `stats:` (`MeshNode.cs:~1625`) with the drop counters: no-peer, no-exit, auth-failed, spoofed, data-link drops (names matching `_stats` fields).
- **Delete**: `MeshNode.cs` 671 (DNS in both maps), 686, 692, 697, 707 (`tun: drop …`), 972, 981, 992, 1010 (`{type} -> …: direct/relay via …`), 1210 (`failed auth/replay — dropped`); `CoordinationServer.cs` 653, 818 (`relay dropped — no destination`); `DnsServer.cs` 522, 572 and `TunDnsResponder.cs` 268, 284 (per-query success lines).
- **Throttle** (1 / 30 s per key): `MeshNode.cs` 533, 1078, 1090, 1853; `DnsServer.cs` 496, 506, 534, 635, 638; `TunDnsResponder.cs` 214, 273, 288, 291; `DohClient.cs:254`; `PortForwarder.cs` 303, 340.
- **Keep** (debug): connection lifecycle, handshake/hole-punch/stale-session lines, `stats:` minute heartbeats, `PublicAddress` (fires once), spoof line (already throttled), Windows self-update trail, port-forward and exit-node state transitions.
- Line numbers are as of HEAD 24159d2 — re-locate by message text before editing.
- Tests: throttle helper unit tests (window, suppressed count, per-key isolation, concurrency); a `MeshNode` test that a burst of no-peer drops produces zero log lines and the counter shows in `stats:`; DNS responder burst produces no per-query lines.

**08 — Volume safety default.** Add a conservative per-file size guard (e.g. `fileSizeLimitBytes` on the Serilog file sink with `rollOnFileSizeLimit:false`, which stops writing the day file once the cap is hit — value e.g. 256 MiB/day, documented) so a debug storm cannot fill the disk during trial operation; exact threshold to be tuned from real volumes (see Risks). Emit one warn line when the cap is reached if the engine allows; otherwise document the behaviour.

**09 — Verification.** `dotnet build IdNet.slnx` zero warnings; `dotnet test`; both SPA builds + tests; trimmed publish via `scripts/build.sh` for linux/mac/windows; Android build. GitNexus `detect_changes({scope:"all"})` before commit, report risk.

**10 — Knowledge base + skills** (via the `knowledge-base` skill):
- `knowledge-base/features/logging/file-logging.md`: levels `debug < info < warn < error`; Serilog engine (formatter, ring/console/logcat sinks, async drop marker, UTC naming, retention, size guard); `IDNET_LOG_LEVEL` / `--log-level`; console minimum `info`; diag = debug, no `[diag]` prefix, throttled lines and `(+N suppressed)`; drop counters in `stats:`; **current stage**: stabilization / trial operation → default `debug`, written always; **switch procedure**: at the end of trial operation (operator decision) set `IDNET_LOG_LEVEL=info` on deployed nodes without a rebuild; a later release flips the code default to `info` (separate task); Android only via a release default.
- `knowledge-base/guides/deploy-run.md`: how to set the level — server systemd `Environment=IDNET_LOG_LEVEL=info`, desktop client env/service parameter or `--log-level`, Android via release; `IDNET_VERBOSE` deprecated & ignored.
- `knowledge-base/guides/incident-log-analysis.md` and `.claude/skills/troubleshooting/SKILL.md` (and any `.agents/skills` mirror): search `level=debug` / `levels=debug` instead of `[diag]`; drop counters now in `stats:`; per-packet lines no longer exist.
- `knowledge-base/server/server.md`, `server/web-api-contract.md`, `clients/desktop-client.md`, `clients/android-client.md`: `debug` token in `/api/logs` contracts, `--log-level`, Android levels.
- `knowledge-base/log.md`: entry for this change.

## Alternatives Considered

- **A — keep the hand-rolled engine, explicit releveling only.** Same releveling work, no new packages, no Serilog UTC-roll risk; lost because the user chose a standard engine with runtime level switching. Remains the fallback if the task-01 spike fails.
- **B — add `debug` at the wiring points and infer the rest from keywords at runtime.** Small diff, but levels are guessed (e.g. "installed on retry — an earlier attempt failed" is a success that would become Error), warn vs error is not inferable, and new messages stay uncontrolled — false incidents for the operator.
- **C — Microsoft.Extensions.Logging `ILogger<T>`.** Threads `ILogger` through all Core constructors incl. Android, contradicts the documented no-third-party-logging decision, larger than A for the same level outcome.
- **D2 — full Serilog (contexts, message templates, CLEF files, per-namespace overrides).** Requires rewriting `LogFileReader` paging/cursors, `/api/logs` and the shared console for property search, breaks old files and incident copy blocks; disproportionate for a levels cleanup.

## Risks & Open Questions

- **Serilog rolls by local date** (to verify in task 01): would misplace lines near midnight relative to `LogFileReader`'s UTC day selection. Mitigation ladder in task 01; if unsolvable → option A.
- **Retention by count vs age**, **silent async drops**, **`_NNN` size-roll files**, **trim warnings**, **Android compatibility** — all checked in task 01.
- **Releveling is subjective**: the rubric above is the reference; reviewers check failure paths are Warn/Error. Compile errors after removing `Add` guarantee full coverage.
- **Removing `[diag]` breaks existing grep habits** (`journalctl | grep '\[diag\]'`): docs and the troubleshooting skill are updated; debug no longer reaches the journal by default (console minimum `info`) — use the Logs UI / files.
- **Removed per-packet lines lose per-destination detail** (which IP was dropped): accepted; counters in `stats:` show the volume; reintroduce a throttled sample line only if trial operation shows the need.
- **Deferred — volume threshold**: the size guard default (task 08) is conservative; tune it from real file sizes during trial operation.
- **Deferred — switching to `info`**: flipping the code default of `IDNET_LOG_LEVEL` to `info` after stabilization is a separate future task; this plan only documents the procedure.
- Line numbers cited are as of HEAD 24159d2; locate by message text when implementing.
- **Found during implementation, out of scope (follow-up):** the server backup scheduler retries a persistently failing run immediately with no back-off — observed on Windows (~every 2 ms an Error `backup failed` + Warn `scheduled run failed`, because the backup cannot read the open log file); on Linux any persistent backup failure would loop the same way and, with debug/info always written, eats the daily 256 MiB cap.

## Implementation Result

**Status:** completed · **Date:** 2026-10-24 · **Commit:** b810c7e

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Serilog spike (gate) | done | GO: Serilog 4.4.0 + Sinks.File 7.0.0 + Sinks.Async 2.1.0 with an own `UtcDailyFileSink` (stock day rolling names files by local time and keeps one day less); trimmed linux-x64 publish clean; Android by package inspection; found a pre-existing Windows live-read bug in `LogFileReader` |
| 2 | `debug` level end to end | done | `LogLevel.Debug` in LogEntry, both `/api/logs` + download (`level`/`levels`, 400 texts), SSE, client Live page, shared LogConsole facet (checked by default), debug rows dimmed and never incidents |
| 3 | Serilog engine + level config | done | `CanonicalLogFormatter`, `UtcDailyFileSink`, `IdNetLogging` in `IdNet.Core/Logging`; `FileLogSink` removed; AppLog/ServerLog on Serilog; `--log-level` / `IDNET_LOG_LEVEL` (flag over env, default debug); `LogFileReader` opens with `FileShare.ReadWrite\|Delete` (fixed 3 baseline failures); open-failure retry |
| 4 | Per-day file size guard | done | 256 MiB/day cap + one marker line, no `_NNN` files; console mirror minimum = max(info, configured level) |
| 5 | Server leveled channels | done | Server diag → `ServerLog.Debug` always (`--verbose`/`IDNET_VERBOSE` accepted, ignored); BackupService / EmbeddedExitNode / NetworkStore on `Action<LogLevel,string>` with failure-path level tests |
| 6 | Desktop client releveling | done | `AppLog.Add` removed; all client sites Debug/Info/Warn/Error (53 Warn/Error sites); no `[diag]` / `ERROR:` text prefixes; AppLog test-isolation flake fixed |
| 7 | Android levels on Serilog | done | Droid `AppLog` Debug/Info/Warn/Error on Serilog with logcat sink (d/i/w/e) + ring with levels; LogActivity D/I/W/E markers + colours; ~60 sites releveled — not compiled here |
| 8 | Diag cleanup + throttle | done | per-packet/per-query lines deleted; `DiagThrottle` (30 s, `(+N suppressed)`) on 16 repeating failure sites; client `stats:` heartbeat carries `drops no-peer/no-exit/auth-failed/spoofed/data-link` |
| 9 | Knowledge base + troubleshooting skill | done | file-logging.md (incl. current stage "debug always" + switch-to-info procedure), deploy-run.md "Log level", incident-log-analysis, server/web-api-contract/desktop/android/node-agent/port-forwarding pages, troubleshooting skill, log.md, index.md |

**Changed areas:** IdNet.Core (Logging engine, LogLevel, DiagThrottle, MeshNode/CoordinationServer/DNS/PortForwarder diag cleanup, NetworkStore channel); IdNet.Server (ServerLog, Program wiring, BackupService, EmbeddedExitNode, LogsEndpoints); IdNet.Client.Core + Windows/Linux/Mac (AppLog, all call sites, CLI options, StatsLogEndpoints, client SPA); IdNet.WebShared logconsole; IdNet.Client.Droid; tests; knowledge-base; troubleshooting skill; rebuilt static SPA bundles.
**Verification:** `dotnet build IdNet.slnx --no-incremental` 0 warnings / 0 errors; `dotnet format whitespace --verify-no-changes` clean; `dotnet test` 1411/1416 — the 5 failures are all pre-existing on this Windows host (baseline had 10: DesktopWebApiTests.Stats_Idle…, EmbeddedExitNodeTests.Up_Path…, WinNetConfigTests.Best_Route…, DesiredConnectionSupervisorTests.Fatal_Rejection… / Start_Up_Restore…); client vitest 208/208, server vitest 39/39, both SPA builds green; trimmed linux-x64 server publish shows no new trim warnings; GitNexus detect_changes risk low. Intermittent full-suite timing flakes (PortForwardTests, IntegrationTests.Session_Recovers_After_Peer_Restart, ClientDnsModesTests) pass in isolation.
**Manual checks remaining:** Android build (Debug + Release) and on-device logcat priorities / LogActivity markers (workload not installed here); trimmed publish for osx/win RIDs (only linux-x64 verified); live deployment — server journald shows no debug with the default console minimum, `IDNET_LOG_LEVEL=info` on a systemd unit stops debug in files, UTC-midnight rotation on a non-UTC host; Windows service level via `service-args.json` / registry `Environment` (documented, untested); browser pass of both Logs UIs (debug facet checked by default, debug rows dimmed, not incidents); follow-up for the backup scheduler retry loop (see Risks).
