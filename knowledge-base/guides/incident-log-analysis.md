---
type: Guide
title: Incident log analysis (client ↔ server)
description: Operator workflow for post-mortems — find a warn/error in the client Logs page, open its ±50-line incident window, copy the from=/to= block into the server admin UI's Logs tab to pull the same UTC time slice of the server's day files; single-timestamp paste gives a ±30 min fallback window. Both consoles share one search component (level facets, contains/exclude text filters, preset windows, match highlighting with n-m navigation, newest-first paging via "load older", follow polling, filtered .log downloads). Where both sides' log files live, rotation/retention/daily-cap facts, reading debug diagnostics (levels=debug, drop counters in the minute stats: line, not in journald), and how to query them raw.
tags: [logging, operations, diagnostics, guide]
status: stable
generated: { by: agent/qwen3.8-flash-next, at: 2026-10-29T22:42:18Z }
sources:
  - id: server-program
    resource: src/IdNet.Server/Program.cs
    title: startup banner lines land in day files; admin code masked (first 4 chars + …) since plan admin-public-exposure-hardening task 01
---

# Incident log analysis (client ↔ server)

The incident workflow both sides were built around ([file logging](../features/logging/file-logging.md)): an error or warning shows up in the client's log panel → click it to see its context window → carry that exact UTC time slice over to the server admin UI and read what happened there at the same moment. **Every timestamp used for cross-machine matching is UTC** — line format `[2026-10-19T12:33:05.123Z] [warn] message`, ISO-8601 with milliseconds, on both sides and in every wire shape (`tsUtc`).

## Where the files live (and how long they stay)

| side | path (UTC day = `YYYYMMDD`) | notes |
|---|---|---|
| desktop client | `<config dir>/logs/idnet-YYYYMMDD.log` — Linux `$XDG_CONFIG_HOME/idnet/logs`, default `~/.config/idnet/logs`; Windows `%LOCALAPPDATA%\idnet\logs` | attached only from desktop entry paths; **Android writes no files** (buffer + logcat only, by design) |
| server | `<data-dir>/logs/server-YYYYMMDD.log` (`--data`, default `./data`) | the startup banner prints the resolved data dir as `data dir : …` |

Rotation is daily at UTC midnight (file names follow the UTC date, never local time); day files older than **7 whole days** are deleted at process start and after each rotation — retention is fixed, no config UI. Each day file is capped at **256 MiB**: past it a `[warn] log writer: daily size cap of 256 MiB reached — …` marker ends the file and the rest of that day lives only in the live ring / Logs UI. Lines are flushed to disk one by one (no buffered loss on a crash), so tailing during an incident works. The console/journal mirrors keep their legacy renderings (`HH:mm:ss.fff msg` client-side via stderr, raw text server-side via stdout) and carry **info and above only** — for cross-machine correlation, and for any debug line, use the **files** or the web UIs; only those carry full timestamps.

## 1. Client side: find and open the incident

Open the client's local web UI → **Logs** page, now split into two sub-tabs (**Live | Search**, `#/logs/search` for the latter):

* **Live** — exactly the old buffer view: the SSE-tailed tail (follow pauses when you scroll up, resumes via ↓ follow), substring filter, copy-all and a `.log` dump of what's on screen. Lines whose level is warn/error are coloured — click one (or Tab to it + Enter/Space): an **incident modal** opens with ±50 lines of context around it. Each row shows its UTC timestamp and a `[warn]`/`[error]` marker; `← prev` / `next →` walk the loaded warn/error occurrences; if the window sits at an edge of what is buffered, deeper file-backed context loads in automatically (the page's own `/api/logs?from=&to=`).
* **Search** — the shared log console over the day files + ring (see "Using the search console" below) for structured queries instead of eyeballing the tail.

## 2. Copy the time slice

Press **copy** in the modal: it emits a parseable block — `from=<ISO>` and `to=<ISO>` bounding the window's earliest/latest known stamps, then a blank line, then all window lines (`from`/`to` are inclusive server-side). That is exactly what step 3 consumes.

## 3. Server side: pull the same slice

Open the admin UI (loopback on the host or `ssh -L`, and via the mesh overlay IP once up — see [mesh-access](mesh-access.md)) → **Logs** tab (`GET /api/logs` contract in [web-api-contract](../server/web-api-contract.md)):

- Paste the copy block into the paste box above the controls: it fills the console's custom-window fields AND immediately loads that slice. A **single ISO timestamp** (no block) also works — you get a ±30 min fallback window around it, adjust if needed. This flow is unchanged from before the console rebuild; old clients' blocks keep landing verbatim.
- Refine with the console's facets and press **search** — opening the tab runs one default-view load (today's newest ~500), everything after that is manual.
- Press **download .log** to save exactly the currently filtered view as a text file (~64 MiB cap, `[truncated at 64 MiB]` marker when cut).

## Reading diagnostics (debug lines)

Diagnostics are the **`debug`** level (the old `[diag]` prefix is gone). While a node runs at the default level `debug` (trial operation, see [deploy-run](deploy-run.md#log-level)) they are in its files and Logs UI — **not in journald / stderr / stdout**, which start at info.

- **Select them by level**, never by text: uncheck everything but `debug` in the console's level facet, or `GET /api/logs?levels=debug` (`levels=debug,warn,error` for diagnostics plus problems); `levels=info,warn,error` hides them. On disk: `grep -h '\] \[debug\] ' …`.
- **Per-packet drop lines no longer exist.** Drops are counted, and the client's minute heartbeat shows them: `stats: udp tx=… rx=…[, link tx=… rx=… up|down], peers=…, control=…, transport=…, drops no-peer=N no-exit=N auth-failed=N spoofed=N data-link=N`. Compare two consecutive `stats:` lines (`q=stats:` with `levels=debug`) to see which counter moves. The server's minute diag keeps its `dropped=` relay counters.
- **Per-query DNS answer lines no longer exist** either; DNS failures still show, throttled.
- **Throttled lines**: a repeating failure logs once per 30 s per kind; the next line of that kind ends with ` (+N suppressed)` — N is how many identical events were swallowed in between.
- A node switched to `info` keeps none of this; restart it with `--log-level debug` / `IDNET_LOG_LEVEL=debug` to collect diagnostics.

## Using the search console (both sides share it)

* **Facets & filters**: level checkboxes debug/info/warn/error (all checked by default, debug included and dimmed; all-checked = no filter), a *contains* field (`q`) and an *exclude* field (`qnot`, substring exclusion under the same compare), plus `ci` (case-insensitive) and `re` (*contains* becomes a regex over the message only) toggles.
* **Preset windows**: chips `15m | 1h | 6h | today | custom` resolve against UTC now; `custom` opens naive-UTC datetime fields. The committed query lands in the URL hash (`#/logs?…`) — copy-pasteable, shareable links.
* **Highlighting & navigation**: every match of *contains* is marked; a `n/m` counter with prev/next buttons walks matches across loaded pages (Enter / Shift+Enter while the results list has focus does the same). Exclusions never highlight.
* **Newest-first paging + load older**: results display newest-first; when more history exists the server hands back an opaque cursor and the console shows **load older**, appending the next older page deduped without disturbing your scroll. Pages are stable snapshots: lines appended to the log after a page was fetched appear above it, never inside already-seen content. Very large scans stop at ~32 MiB or ~1 s per page and stay resumable via the same button.
* **Follow toggle** (server tab): polls for newer entries every ~2 s while on, prepending them live; transient poll failures self-recover on the next tick. On the client, live tailing lives in the SSE-backed Live sub-tab instead.
* A row click pins a detail pane below the list: full message plus ±20 context lines from the files.

## Raw access and scripting

Both sides answer the same filter shape over HTTP (`Authorization: Bearer <token>`): `GET /api/logs?from=&to=&level=&levels=&q=&qnot=&re=&ci=` → `{entries:[{tsUtc,level,message}]}` (the server also returns a `truncated` flag; the client answers the legacy `{lines}` only when **no** params are given). Add `sort=newest&limit=N` for newest-first pages — the answer then carries `truncated` and, while older content remains, a `nextCursor` you pass back as `cursor=<token>&sort=newest` to resume. `GET /api/logs/download?<same filters>` streams the rendered matches as a text/plain attachment (~64 MiB cap + `[truncated at 64 MiB]` line). Or read the files directly — every line parses exactly as `[<ISO-UTC ms>] [<debug|info|warn|error>] <message>`, so plain grep/awk work:

```bash
grep -h '\[2026-10-19T12:3' ~/.config/idnet/logs/idnet-*.log | sort   # one client hour, chronological
curl -s -H "Authorization: Bearer $TOKEN" \
  'http://127.0.0.1:8788/api/logs?from=2026-10-19T12:32:55Z&to=2026-10-19T12:34:05Z&level=warn'
curl -s -H "Authorization: Bearer $TOKEN"   'http://127.0.0.1:8788/api/logs?levels=debug&q=stats:&sort=newest&limit=5'   # last five stats heartbeats with drop counters
```

## Caveats worth knowing

- A `[warn] log writer: dropped N line(s)…` marker in a file means the async writer overflowed or hit IO failure — treat it as "the gap is real, check disk", not an application event. A `daily size cap … reached` marker means that day's file stopped there (the live ring still has the newest lines).
- The server's day files contain its startup banner **including** `psk in use` and the admin-code line — masked since plan admin-public-exposure-hardening task 01 (only the first 4 chars + `…` ever reach a file; older builds wrote the full code there, so pre-fix day files are secret material) (accepted trade-off: loopback-only admin host; post-mortems see exactly what was printed live). Restrict file permissions accordingly (`<data>` is already operator-owned).
- The client stderr / server stdout mirrors carry info+ only. Android writes no files: its in-app log panel marks each line `D`/`I`/`W`/`E`, and logcat carries the same lines with priorities `d/i/w/e` under tag `idnet` (`adb logcat -s idnet`; `adb logcat idnet:I *:S` hides debug).
