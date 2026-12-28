---
type: Component
title: Hang watchdog (the client's self-restart monitor)
description: 'A dedicated monitor thread in the shared client host: it samples the live resolver''s DNS query counter and posts thread-pool latency probes, and a sustained stall — the counter frozen for 60 s while the pool fails its probes twice in a row — is logged with its reason (ring + log store) and exits the process, so the service supervisor (procd / systemd) restarts it in ~5 s instead of the starved process sitting half-open.'
tags: [client, watchdog, resilience, thread-pool, dns, openwrt]
status: stable
generated: { by: agent/96-qwen4-35b-a3b, at: 2026-12-28T03:05:00+05:00 }
---

# Purpose

The client's last line of defence against a process-wide hang — the shape a thread-pool starvation freeze leaves
behind: the web UI stops answering, the control link goes half-open, the resolver's socket accumulates an unread
backlog, and the process ignores SIGTERM (a .NET shutdown also needs pool threads) until the supervisor SIGKILLs it.
The hang watchdog — `HangWatchdog` (`src/IdNet.Client.Core/App/HangWatchdog.cs`, shared by every client built on
`Client.Core`: Linux, macOS, Windows, OpenWrt) — turns that worst case into a logged
~5 s restart: a **dedicated monitor thread** (never the pool — its whole job is to fire when the pool is stuck) that
samples progress and posts liveness probes, and exits the process with a reason in the log so the service supervisor
(procd on OpenWrt, systemd elsewhere) respawns it.

It complements the starvation hardening it follows, not replaces it: the resolver's own drain already survives pool
starvation on its dedicated receive thread, and the redirect bring-up runs on the engine's dedicated DNS-gate thread
([client DNS egress](../system-dns/client-dns-modes.md)). The watchdog owns the case nothing else can fix from inside
a starved process: the pool itself never recovers.

# The stall signature

Two independent signals, sampled together every `DefaultSampleInterval` (5 s):

- **The DNS-progress sample** — `Engine.DnsProgressSampler`: the live session's resolver query counter
  (`DnsServer.Counters.Queries`), or **0 while no session/resolver is live** (a counter that cannot move without a
  live resolver). A sampler fault reads as "no progress", never as a crash.
- **The thread-pool latency probe** — one `ThreadPool.QueueUserWorkItem` + `TaskCompletionSource`, awaited with
  `DefaultProbeTimeout` (5 s). A healthy pool runs it in microseconds, so a timeout means severe saturation, not
  busyness; a pool that refuses the work counts as failed too.

A stall is **sustained** only when BOTH hold: the counter frozen for at least `DefaultStallDuration` (**60 s**) AND
the probes failing `FailingProbesToAct` (**2**) times in a row (~10 s of failing probes). Conservative by
construction — a false positive would restart the tunnel:

- a frozen counter alone is normal idle traffic (a healthy pool answers the probe instantly) — never acts;
- a moving counter never acts, even while probes hiccup (the process is doing work);
- a single probe hiccup between healthy ones (a GC pause, a memory-pressure stall) never acts — the two-consecutive
  failure guard holds the exit back even with the counter frozen far longer than the stall duration.

# What it does

On a sustained stall, in order:

1. `AppLog.Error` — `hang watchdog: the process looks hung — the DNS query counter has been frozen for <N> s and
   thread-pool latency probes are timing out; exiting so the service supervisor restarts the client` — the reason
   rides the ring AND the SQLite log store, so the post-mortem has it (the [incident workflow](../../guides/incident-log-analysis.md)).
2. `StoreFlushGrace` (2 s) — AppLog's store writer is async (Serilog's buffer absorbs the line); the line gets a
   moment to land before the process goes. A `Stop()` landing during the grace cancels the exit — a shutdown in
   flight owns the exit now.
3. `Environment.Exit(1)` — the supervisor's restart cue: procd's respawn (`3600 5 0`) or systemd's restart policy
   brings the client back in ~5 s.

# Lifecycle

- **Started** by `ClientHost` for the whole run (the same place the control-link plumbing is wired), sampling the
  session the engine holds at the time — a live session's resolver counter, 0 while idle.
- **Stopped at the top of `ClientHost`'s shutdown** (inside the once-guarded teardown): nothing acts mid-teardown —
  a stall during a shutdown is the exit's business, not a restart's.
- `Start`/`Stop` are idempotent; the monitor thread is a background thread (`idnet-hang-watchdog`) that never holds
  the process open; `Stop` cancels the wait, joins bounded (10 s — a monitor mid-probe wait leaves with it at most
  one probe timeout later) and disposes; `Dispose` is `Stop`.

# Interface

| member | notes |
|---|---|
| `HangWatchdog(Func<long> sampleDnsProgress)` | the production shape — the DNS-progress sampler (the engine's `DnsProgressSampler`); every knob at its default |
| `Start()` / `Stop()` / `Dispose()` | idempotent monitor control (see Lifecycle) |
| `DefaultStallDuration` (60 s) | how long the counter may stay frozen (while the pool fails its probes) before the exit |
| `DefaultSampleInterval` (5 s), `DefaultProbeTimeout` (5 s), `FailingProbesToAct` (2), `StoreFlushGrace` (2 s) | the sampling/posture constants (internal) |
| internal ctor seams | `probeOverride` (scripts the probe verdict without touching the pool), `exit` (the exit action), `sampleInterval`/`probeTimeout`/`stallDuration`/`storeFlushGrace` — a sustained stall is exercised in well under the production 60 s and the exit never touches a real process |

# Verification

`HangWatchdogTests` (the seams script the probe verdict and the exit — nothing waits for a real 60 s or touches a
real process): a sustained stall logs the reason and exits with code 1; a frozen counter with a healthy pool never
exits (idle traffic); a moving counter with failing probes never exits; a single probe hiccup never exits; `Stop`
ends the monitor (idempotent, no exit afterwards).

# Caveats

- The watchdog restarts the process, not the session: the restart re-joins nothing by itself — the desired-state
  reconnect ([client self-update](../client-updates/client-self-update.md)) brings the tunnel back.
- It watches the whole process; the DNS counter is the progress signal, not the scope. A hang that leaves the counter
  moving (the resolver answering) is not its case — and correctly so: a process that answers DNS is not hung.
- The threshold trades sensitivity for safety: a legitimate stall shorter than 60 s, or one that recovers before two
  consecutive failing probes, is never acted on — the field evidence (a starved process ignoring SIGTERM until the
  supervisor SIGKILLed it) is what the 60 s + two-probe bar sits behind.