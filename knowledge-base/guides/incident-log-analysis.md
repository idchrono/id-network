---
type: Guide
title: Incident log analysis (client ↔ server)
description: 'Operator post-mortem workflow: find a warn/error in the client Logs console, note its UTC time window, search the same window on the server admin Logs page; the shared search console and where logs are stored.'
tags: [logging, operations, diagnostics, guide]
status: stable
generated: { by: agent/qwen3.8-flash-next, at: 2026-11-24T19:30:00+05:00 }
sources:
  - id: issue-306
    resource: https://github.com/idchrono/id-network/issues/306
    title: 'Presence liveness cycles in the lab — reading the ~60 s join/leave lockstep and the ~10 s forwarder close cycle in the logs (task 03: the lab rig TCP forwarder is the closing side, a rig artifact)'
  - id: issue-171-report
    resource: https://github.com/idchrono/id-network/issues/171
    title: 'The one-file diagnostic report replaces manual log archaeology for DNS incidents'

  - id: plan-unify-log-viewer
    resource: https://github.com/idchrono/id-network/issues/42
    title: Unify server & client web-UI log viewers into one shared console page
  - id: plan-per-client-keys
    resource: https://github.com/idchrono/id-network/issues/17
    title: "Per-client keys: replace the network pre-shared key with Noise IK client↔server sessions (import-only profiles)"
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: server-program
    resource: src/IdNet.Server/Program.cs
    title: startup banner lines land in <data>/idnet.db; admin code masked (first 4 chars + …) since plan admin-public-exposure-hardening task 01
  - id: store
    resource: src/IdNet.Storage/SqliteLogStore.cs
    title: SQLite log store — logs(id, ts_utc ms, day yyyyMMdd, level, message); 7-day prune at open + day rollover; Prune powers POST /api/logs/clean
  - id: issue-192-server-web-host
    resource: https://github.com/idchrono/id-network/issues/192
    title: 'Server web UI: opt-in bind address with deploy and firewall support (the bind later became a settings.json-backed Web UI setting in #236)'
---

# Incident log analysis (client ↔ server)

Both web UIs show the same Logs page — a management strip above one shared search console ([logging](../features/observability/file-logging.md)) — so an incident is followed across devices by **time window**: an error or warning shows up in the client's Logs console → click it for its context → note its UTC time window → search that same window on the server admin UI's Logs page and read what happened there at the same moment. **Every timestamp used for cross-machine matching is UTC** — line format `[2026-10-19T12:33:05.123Z] [warn] message`, ISO-8601 with milliseconds, on both sides and in every wire shape (`tsUtc`). Logs are stored in **SQLite databases now**, not files — everything below reflects that (plan sqlite-storage-and-server-dashboard).

For **DNS incidents** the manual walk has a one-shot shortcut since [#171](https://github.com/idchrono/id-network/issues/171): **Diagnostics → download report (.md)** — or `idnet doctor report [file]`, or `GET /api/diag/report` — saves state, the DNS counters incl. `receiveErrors`, the last doctor run, the platform DNS-redirect/leak-guard probe verdicts and the last 24 h of warn/error lines into one secret-free Markdown file, safe to hand to a colleague or an AI agent as-is. It usually replaces the log archaeology below entirely (see [diagnostics doctor](../features/observability/diagnostics-doctor.md)).

## Where the logs live (and how long they stay)

| side | storage | notes |
|---|---|---|
| desktop client | `<config dir>/idnet.db` — Linux `$XDG_CONFIG_HOME/idnet/`, default `~/.config/idnet/idnet.db`; Windows `%LOCALAPPDATA%\idnet\` | attached only from desktop entry paths; **Android keeps no database at all** (ring buffer + logcat only, by design) |
| server | `<data-dir>/idnet.db` (`--data`, default `./data`) | one WAL database shared by three tables: `logs`, `traffic_monthly`, `host_samples`; the startup banner prints the resolved data dir as `data dir : …` |

Retention is fixed at **7 whole UTC days**: rows strictly older than that are deleted at process start and once per day rollover — no config UI, but each web UI's Logs view has a **clean** button (`POST /api/logs/clean`, same 7-day horizon) that runs the prune on demand and reports what it deleted. There is no daily size cap anymore. Writes go through an async Serilog pipeline into the WAL database — very recent lines may still sit in the write-ahead log or the ring until flushed, so during a live incident use the Logs UI (it merges the ring) rather than reading the DB file directly. The console/journal mirrors keep their legacy renderings (`HH:mm:ss.fff msg` client-side via stderr, raw text server-side via stdout) and carry **info and above only** — for cross-machine correlation, and for any debug line, use the **Logs UIs**; only those carry full timestamps.

## 1. Client side: find the incident and note its window

Open the client's local web UI → **Diagnostics → Logs** sub-tab (`#/diagnostics/logs`; the old `#/logs` bookmark rewrites in place, plan #124): the management strip (level selector + source badge, **download .log** / **download .gz**, **clean older than 7 days**) above the shared console (see "Using the search console" below).

* Narrow to the problem: uncheck `debug`/`info` in the level facet (or type a *contains* term), pick a preset window (`15m | 1h | 6h | today`) and press **search**; turn **follow** on to watch new lines arrive (~2 s polling).
* Rows are display-only — a click opens nothing (the row click used to pin a detail pane with ±20 context lines; it was removed by request). The full message stays readable because long lines wrap to the console width, continuations under the message column (#230).
* Note the **UTC window** around it — the row's `tsUtc` give or take the minutes you care about. The committed query also sits in the URL hash (`#/diagnostics/logs?…`), so a client-side search is shareable as a link.

## 2. Server side: search the same window

Open the admin UI (loopback on the host or `ssh -L`, and via the mesh overlay IP once up — see [mesh-access](mesh-access.md)) → **Logs** page (`GET /api/logs` contract in [web-api-contract](../server/web-api-contract.md)) — the same strip and console:

- Choose the **custom** time chip and enter the noted window (`from`/`to` are naive UTC and inclusive server-side), then press **search** — opening the page runs one default-view load (the newest page), everything after that is manual. Facets and filters work the same as on the client.
- Press **download .log** to save exactly the committed search as a text file (~64 MiB cap, `[truncated at 64 MiB]` marker when cut); **download .gz** saves the same filtered content gzipped (`logs-<stamp>.log.gz`) — handy for attaching a whole retained window to a ticket. The client's strip does the same against its own store (`idnet-client-<stamp>.log[.gz]`).
- If the incident happened while the node ran at a too-quiet level, flip the **level selector** to `debug` right there (applies instantly, persists across restarts via settings.json) — unless a startup flag/env overrides it, which the badge + warning spell out. See [deploy-run](deploy-run.md#log-level).

## Reading diagnostics (debug lines)

Diagnostics are the **`debug`** level (the old `[diag]` prefix is gone). While a node runs at the default level `debug` (trial operation, see [deploy-run](deploy-run.md#log-level)) they are in its database and Logs UI — **not in journald / stderr / stdout**, which start at info.

- **Select them by level**, never by text: uncheck everything but `debug` in the console's level facet, or `GET /api/logs?levels=debug` (`levels=debug,warn,error` for diagnostics plus problems); `levels=info,warn,error` hides them. Raw in the DB: filter on `level = 0` (see the sqlite3 example below).
- **Per-packet drop lines no longer exist.** Drops are counted, and the client's minute heartbeat shows them: `stats: udp tx=… rx=…[, link tx=… rx=… up|down], peers=…, control=…, transport=…, drops no-peer=N no-exit=N auth-failed=N spoofed=N data-link=N`. Compare two consecutive `stats:` lines (`q=stats:` with `levels=debug`) to see which counter moves. The server's minute diag keeps its `dropped=` relay counters.
- **Per-query DNS answer lines no longer exist** either; DNS failures still show, throttled.
- **Throttled lines**: a repeating failure logs once per 30 s per kind; the next line of that kind ends with ` (+N suppressed)` — N is how many identical events were swallowed in between.
- A node switched to `info` keeps none of this; flip it back to `debug` from the Logs UI (or restart it with `--log-level debug` / `IDNET_LOG_LEVEL=debug`) to collect diagnostics.

## Using the search console (both sides share it)

* **Facets & filters**: level checkboxes debug/info/warn/error (all checked by default, debug included and dimmed; all-checked = no filter), a *contains* field (`q`) and an *exclude* field (`qnot`, substring exclusion under the same compare), plus `ci` (case-insensitive) and `re` (*contains* becomes a regex over the message only) toggles.
* **Preset windows**: chips `15m | 1h | 6h | today | custom` resolve against UTC now; `custom` opens naive-UTC datetime fields. The committed query lands in the URL hash (a `?…` tail on the host's page hash — `#/diagnostics/logs?…` in the client, `#/logs?…` in the admin UI) — copy-pasteable, shareable links.
* **Highlighting & navigation**: every match of *contains* is marked; a `n/m` counter with prev/next buttons walks matches across loaded pages (Enter / Shift+Enter while the results list has focus does the same). Exclusions never highlight.
* **Newest-first paging + load older**: every page request carries `sort=newest` and results display newest-first; when more history exists the server hands back an opaque cursor and the console shows **load older**, appending the next older page deduped without disturbing your scroll. Pages are stable snapshots: lines appended to the log after a page was fetched appear above it, never inside already-seen content. Very large scans stop at ~500 000 rows scanned or ~1 s per page and stay resumable via the same button.
* **Follow toggle** (both pages): polls for newer entries every ~2 s while on, prepending them live; transient poll failures self-recover on the next tick.
* **Clean older than 7 days** (strip): previews what would go (count + oldest line) in a confirm dialog before deleting anything.

## Raw access and scripting

Both sides answer the same filter shape over HTTP (`Authorization: Bearer <token>`): `GET /api/logs?from=&to=&level=&levels=&q=&qnot=&re=&ci=` → `{entries:[{tsUtc,level,message}]}` (the server also returns a `truncated` flag; the client answers the legacy `{lines}` only when **no** params are given). Add `sort=newest&limit=N` for newest-first pages — the answer then carries `truncated` and, while older content remains, a `nextCursor` you pass back as `cursor=<token>&sort=newest` to resume. `GET /api/logs/download?<same filters>` streams the rendered matches as a text/plain attachment (~64 MiB cap + `[truncated at 64 MiB]` line); `GET /api/logs/archive?<same filters>` is the same content gzipped. For raw database reads use `sqlite3` against `<data|config>/idnet.db` — one row per line (`ts_utc` = Unix ms UTC, `day` = yyyyMMdd int, `level`: 0=debug 1=info 2=warn 3=error):

```bash
curl -s -H "Authorization: Bearer $TOKEN" \
  'http://127.0.0.1:8788/api/logs?from=2026-10-19T12:32:55Z&to=2026-10-19T12:34:05Z&level=warn'
curl -s -H "Authorization: Bearer $TOKEN"   'http://127.0.0.1:8788/api/logs?levels=debug&q=stats:&sort=newest&limit=5'   # last five stats heartbeats with drop counters

# one client hour straight from the database, chronological (open read-only; WAL lets you query a live node)
sqlite3 -readonly ~/.config/idnet/idnet.db \
  "SELECT datetime(ts_utc/1000,'unixepoch')||' ['||CASE level WHEN 0 THEN 'debug' WHEN 1 THEN 'info' WHEN 2 THEN 'warn' ELSE 'error' END||'] '||message FROM logs WHERE day=20261019 AND ts_utc BETWEEN strftime('%s','2026-10-19 12:30:00')*1000 AND strftime('%s','2026-10-19 13:30:00')*1000 ORDER BY ts_utc;"
```

## Caveats worth knowing

- A `[warn] log writer: dropped N line(s)…` row means the async writer overflowed or hit store failure — treat it as "the gap is real, check disk", not an application event. (The old `daily size cap … reached` marker is gone together with the day files.)
- The server's stored lines include its startup banner: the `server key :` line carries only the server's **public** key (not secret; plan #17 replaced the old network-secret banner line), and the admin-code line is masked since plan admin-public-exposure-hardening task 01 (only the first 4 chars + `…` ever reach storage; builds before that fix wrote the full code into their day files, so pre-fix day files are secret material) (accepted trade-off: the admin host is loopback by default; post-mortems see exactly what was printed live). `<data>`/`<config>` are already operator-owned; remember a backup archive deliberately carries **no** `idnet.db*`, so restoring starts logs/metrics empty.
- The client stderr / server stdout mirrors carry info+ only. Android writes nothing to disk: its in-app log panel marks each line `D`/`I`/`W`/`E`, and logcat carries the same lines with priorities `d/i/w/e` under tag `idnet` (`adb logcat -s idnet`; `adb logcat idnet:I *:S` hides debug). Its `/api/logs*` routes answer from the ring alone.
- **A ~60 s join/leave lockstep over a *quiet* member was the #306 heartbeat gate, not churn.** Signature: `presence: node=<8-hex> silent for over 45s — evicted, control connection closed` (debug, server store) landing 45–60 s after that member's last *sent* frame, `[mesh] - <name> left` / `[mesh] + <name> joined` every ~60 s for every member EXCEPT one that flaps faster than the 15 s client heartbeat cadence — its PeerJoined/PeerLeft broadcasts used to keep the others silent toward the server (they answered the storm but never pinged), and only the reaped clients re-register. Fixed (#306): the `ControlPing` cadence is unconditional. If the lockstep still appears on current builds, some member really is re-registering — search the same window for that one's connect lines and chase it there.
- **A ~9–10 s `server closed … clean EOF` cycle on the tcp transport behind a lab forwarder is a rig artifact, not a server close.** The #287 phone-rig path (`adb reverse` + a userspace Python TCP forwarder) leaves the forwarder's upstream socket with a **permanent 10 s `recv()` timeout**: on a quiet mesh the server may write toward a client only pongs and membership broadcasts, so after 10 quiet seconds the forwarder times out and FINs **both** sockets — the client logs a byte-identical `server closed … clean EOF` and the server just a bare `tcp: … closed node=` line with NO `presence:` line and no reason. Tell it apart from a real reap by cadence (exactly ~10 s, not 45–60 s) and by that missing `presence:` line; direct connections (no forwarder) show zero such closes, and bare `adb reverse` alone holds an idle TCP link untouched for 300 s. Don't open a product incident for it — fix or bypass the forwarder.
