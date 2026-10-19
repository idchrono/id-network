---
type: feature
status: completed
updated: 2026-10-19
created: 2026-10-19
---

# File Logging + Incident Analysis

## Status: Completed (2026-10-19 — 0b2748c)

## Summary

Write client and server logs to daily-rotated files (7-day retention) with levels (Info/Warn/Error) and an asynchronous writer, and build log-analysis tools into both web UIs: on the client, clicking a warn/error line opens an incident window (the line ± n messages); on the server, a new Logs section finds the same time window by timestamp. The wire protocol is not extended.

## Context

From a find-a-way session (decision record below is settled):

- Today `AppLog` (`src/IdNet.Client.Core/AppLog.cs`) is a 500-line in-memory ring buffer mirrored to stderr (journald when systemd-managed). The server logs via ~30 raw `Console.WriteLine` calls in `src/IdNet.Server/Program.cs` — no files anywhere, and ring-buffer lines are lost on restart, which makes post-incident analysis impossible.
- The user's workflow: an incident shows up as an error/warning line in the client's log panel; the user clicks it, sees context (± n messages), then opens the server web UI and pulls the same time window by timestamp. Both sides need a usable log viewer.
- Consumers of the current log surface that must keep working: web UI log panel (`EventsEndpoint` SSE, `StatsLogEndpoints` GET /api/logs → `AppLog.Snapshot()`), tests matching `Snapshot()` substrings (`tests/IdNet.Tests/TokenFileTests.cs`), Android `AppLog.Add` call sites (Android stays as-is: buffer only, no files).
- Server web UI is loopback-only by design (knowledge-base/server/server.md) — the log endpoints live behind that existing surface, no new public endpoints.

## Scope

**Included**
- Log levels (Info/Warn/Error) on the client side; existing `AppLog.Add(string)` becomes Info (source-compatible).
- Shared file-log sink: async write (Channel + background writer), daily files, 7-day retention, UTC timestamps in the line format (critical for matching timestamps across machines).
- Server-side log helper replacing raw `Console.WriteLine` in `Program.cs` (console output preserved — journal keeps working).
- `GET /api/logs?from=&to=&level=&q=` on both sides (loopback, behind existing web-UI auth), reading ring buffer + files.
- Client web UI: warn/error lines clickable → incident modal (line ± ~50 lines, prev/next incident navigation).
- Server web UI: Logs section — timestamp-range picker (paste a client timestamp), level filter, text search.

**Excluded**
- Android file logging (stays: in-memory buffer + logcat).
- Wire-protocol changes (no logs-fetch control frame).
- Structured/JSON log format, log shipping, external aggregation.
- Retention configuration UI (fixed 7 days / daily rotation in v1).

## Acceptance Criteria

- [x] Desktop client writes `idnet-YYYYMMDD.log` under the existing state dir (`~/.config/idnet/logs`, `%LOCALAPPDATA%\idnet\logs`; plan's literal `~/.idnet` superseded by ConfigPaths convention); server writes `<data-dir>/logs/server-YYYYMMDD.log`.
- [x] Files rotate at UTC midnight; files older than 7 days are deleted on startup and on rotation.
- [x] Logging never blocks the caller: enqueue into a bounded channel, background task writes (overflow = counted drop + drain marker); IO failure degrades to counted drops without throwing into the logging path.
- [x] File line format is `[2026-10-19T12:33:05.123Z] [warn] message`; existing `TokenFileTests` substring assertions on Snapshot() pass; legacy UI/SSE payloads stay compatible (SSE gains additive `level`/`tsUtc`).
- [x] All server `Program.cs` log lines flow through the helper with a level (`--help`/`--version` keep raw stdout); console output shape preserved byte-for-byte on journald.
- [x] `GET /api/logs?from=&to=&level=&q=` works on both sides: filters honored, unauthorized requests rejected like every other route; client keeps the legacy `{lines}` payload when unfiltered.
- [x] Client web UI: warn/error rows are clickable and open an incident view with ± 50 lines around the clicked line; keyboard reachable; prev/next incident buttons jump between occurrences (±n = constant, not user-configurable — deferred).
- [ ] Server web UI: a Logs section lists available day files, accepts a pasted/entered timestamp, renders the window around it, supports level + text filters. *(Everything except the "list of available day files" hint — skipped as not derivable from the endpoint response; documented deviation in task 06 Result.)*
- [x] Old behavior intact: web UI log panel, `/api/events` SSE, journal output on both sides (5 runtime-failure lines moved stderr→stdout — merged journald text identical).
- [x] Tests: sink rotation/retention/degrade, endpoint filtering matrices on both sides, level assignment compatibility (`Add` = Info), timestamp round-trip between the two UIs.

## Approach

1. **Shared log core in `IdNet.Core`** (new `Logging/` folder): `LogLevel`, a `LogLine` record (UtcTimestamp, Level, Message), and `FileLogSink` — accepts lines via `Channel<LogLine>`, background task appends to the UTC-day file, rotates at midnight, prunes >7 days, opens files with `FileShare.Read`, retries/buffers briefly on transient IO errors, drops on persistent failure. Constructor takes a directory + file-name prefix so client and server share it.
2. **Client wiring:** `AppLog` gains `Info/Warn/Error` (`Add` → `Info`), timestamps include the date in UTC for the sink (UI display format unchanged), enqueues to the shared sink. Initialization in `ClientHost` with the `~/.idnet/logs` path from the existing platform data-dir conventions (knowledge-base/clients/desktop-client.md).
3. **Server wiring:** a static `ServerLog` helper in `IdNet.Server` (same sink core); replace the ~30 `Console.WriteLine` call sites in `Program.cs` (keep a console mirror inside the helper so journal output is unchanged).
4. **Query endpoint:** shared `LogQueryEndpoint` (or per-side mappers following the existing endpoint patterns, e.g. `ServerAddressEndpoint`) — parse `from/to/level/q`, read day files lazily (stream lines, filter, cap response size), merge today's live lines.
5. **Client UI:** incident modal on the log page (React source under the client UI project, built via `scripts/ui-build.sh`); warn/error rows get an affordance; ± n configurable constant, default 50.
6. **Server UI:** Logs section in the React admin UI; timestamp input, day-file picker, filters.
7. **Tests** in `tests/IdNet.Tests/`: sink behavior (rotation, retention, degrade-on-error), endpoint filter matrix, `Add`-is-Info compatibility, a cross-side timestamp round-trip (client incident timestamp → server endpoint returns the same window).

### Before / After

```mermaid
flowchart LR
    subgraph Before
        A1[AppLog ring buffer 500] -->|SSE + /api/logs| UI1[Client web UI]
        A1 --> stderr[journal via stderr]
        S1[Program.cs Console.WriteLine] --> stdout[journal via stdout]
    end
    subgraph After
        A2[AppLog ring buffer 500 + levels] --> CH[Channel async writer]
        S2[ServerLog helper] --> CH
        CH --> FILE[(daily files<br/>7d retention, UTC)]
        A2 -->|SSE + /api/logs| UI2[Client web UI<br/>+ incident modal]
        S2 --> stdout[journal via stdout]
        S2 -->|/api/logs| SUI[Server web UI Logs section]
        UI2 -. same timestamp .-> SUI
    end
```

## Alternatives Considered

- **Option A′ — control-frame `logs-fetch` (client pulls server logs over the mesh protocol):** one-button cross-fetch, but extends the wire protocol, needs version-compat degradation with old servers, and touches `CoordinationServer/Client`. Lost to D: the user chose symmetric per-side tools, and the protocol stays untouched.
- **Option B — new authenticated HTTP endpoint for clients on the server's public TCP port:** simpler than a control frame but opens a new public auth surface on a server that is deliberately loopback-only + downloads-only. Rejected: security surface for no real gain.
- **Option C — file logs only, no viewer tooling:** minimal diff but does not meet the incident-analysis goal. Rejected per user requirements.
- **Option B′ — adopt Serilog / Microsoft.Extensions.Logging everywhere:** levels + rotation for free, but a large diff across ~150 static `AppLog.Add` call sites plus DI plumbing where none exists (Android statics). Rejected for scope; levels are implemented in the shared sink instead.

## Risks & Open Questions

- **Risk — timestamp matching across machines:** both sides must log UTC; user-entered timestamps on the server assume the user converts from the client's displayed local time. Mitigation: the client incident modal shows the UTC timestamp prominently and offers a copy button.
- **Risk — disk growth:** a chatty client writing every diag line at Info could produce large files. Mitigation: keep `[diag]`-class lines behind the existing verbose gate (server) and cap sink write rate is not needed if volume matches current stderr volume; revisit if live volume proves higher.
- **Risk — `Console.WriteLine` replacement in `Program.cs` is wide (~30 sites):** mechanical but touches the whole startup path; detect_changes before commit.
- **Open question — none** (all settled in find-a-way: coverage, rotation, levels, async, viewer scope).

## Implementation Result

**Status:** completed · **Date:** 2026-10-19 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Log core in IdNet.Core | done | `src/IdNet.Core/Logging/`: LogLevel, LogEntry (`[ISO-Z] [lvl] msg` render+strict parse), FileLogSink (bounded channel ~8192 counted drops, daily UTC files, 7-day prune, clock seam), LogFileReader.Query; +16 tests |
| 2 | Client: levels, async file sink, /api/logs query | done | AppLog gains Warn/Error (`Add`=Info) with structured ring behind legacy Snapshot(); sink attached at desktop entry only (Android has a separate AppLog class → untouched); SSE `log` frame += level/tsUtc; GET /api/logs filters from/to/level(floor)/q merged ring+files deduped cap 5000, unfiltered payload byte-compatible |
| 3 | Server: ServerLog helper, replace Console.WriteLine sites | done | `IdNet.Server.Logging.ServerLog` (Info/Warn/Error + Recent() ≤500), Initialize right after dataDir; all ~30 log call sites migrated with levels — only --help/--version keep raw stdout; journald text/order byte-identical (deviation: 5 runtime-failure lines moved stderr→stdout); banner/token lines go to the file on the loopback admin host (accepted) |
| 4 | Server GET /api/logs query endpoint | done | `LogsEndpoints.cs` behind ApiResults.Authorized → `{entries:[{tsUtc,level,message}],truncated}`, default newest ≤500 ring+today-tail deduped; +10 tests incl. traversal-garbage and malformed-param 400s |
| 5 | Client UI: incident window modal | done | warn/error rows clickable/keyboard → ±50-line incident modal with UTC ts + level per row, copy block `from=<ISO>\nto=<ISO>`+lines (inclusive server semantics), prev/next incident nav, edge deep-fetch via /api/logs; +11 vitest tests; client bundle regenerated |
| 6 | Server UI: Logs section | done | admin SPA LogsModal — from/to datetime inputs, paste of the client copy block or lone ISO ts (±30 min fallback), level select all/info/warn/error, q search, truncated banner; server ui gained vitest infra mirroring the client's; +12 tests; bundle regenerated. Deviation: "available day files" hint skipped (not derivable from response) |
| 7 | Update knowledge-base via skill | done | new `features/logging/file-logging.md` concept + `guides/incident-log-analysis.md`; updated server/web-api-contract, clients/desktop-client, core/node-agent; index.md sections; log.md entries for 2026-10-19 (uncommitted) |

**Changed areas:** IdNet.Core/Logging (new); Client.Core AppLog + web endpoints + LogsPage/store/utils/style + regenerated bundle; Server Program.cs migration + Logging helper (new) + LogsEndpoints (new) + WebServer route map; server admin SPA (+vitest infra, package.json/vite.config touched for it); knowledge-base.
**Verification:** final run — `dotnet build IdNet.slnx` ok; `dotnet test tests/IdNet.Tests`: 1104/1104 passed (baseline 1064 + 39 new, incl. xunit `[Collection("server-log")]` isolation for the process-wide log statics); client ui vitest: 156 passed; server ui vitest: 12 passed; both committed bundles regenerated via `scripts/ui-build.sh`; GitNexus detect-changes run per task (cumulative-tree "critical" reflects this feature's own uncommitted diff, no partial/truncated flags).
**Manual checks remaining:** live browser walkthrough of the client incident modal against a running tunnel and of the server admin Logs section over a real data dir; multi-day rotation + 8th-day prune on a real machine; `journalctl` spot check that journald output is unchanged for both binaries (esp. the 5 stderr→stdout-moved lines); ±n configurability deferred by design decision in task file ACs (constant n=50).
