---
type: Guide
title: Mesh peer join/leave flapping — identify and remedy
description: 'A mesh peer that logs `[mesh] - <name> left` / `[mesh] + <name> joined` every ~60 s is re-registering from its own side: the peer''s control link goes silent or dies, and the server''s presence reaper (45 s) and the client''s dead-link check (60 s) shape the cycle. Peer-side power-management steps, the build floor, the deciding log lines and what to capture if the flap persists.'
tags: [mesh, operations, troubleshooting, guide]
status: stable
generated: { by: agent/96-qwen4-35b-a3b, at: 2026-12-31T16:20:07+05:00 }
---

# Mesh peer join/leave flapping

A member's presence line is raised only from the server's directory: `[mesh] + <name> joined  (<overlay-ip>)`
on a peer's first sight after a departure, `[mesh] - <name> left` on its `PeerLeft` — or from a registration-snapshot
reconcile that prunes a sessionless peer the snapshot does not carry, a member that left while this node was offline
([node-agent](../core/node-agent.md)). Each joined→left pair is therefore **one control-connection teardown plus one
re-registration of that peer** — the peer's own link flaps, not the mesh's routing. The deciding log lines and the
window-search workflow are the [incident log analysis](incident-log-analysis.md) guide; this page is the remedy.

## Mechanism space on current builds

The server evicts a member (`PeerLeft` broadcast + control-socket close) from exactly three places: the control read
loop's end (the peer's socket closed or reset), the **presence reaper** (a member silent longer than the 45 s presence
timeout, swept every 15 s), and revocation (logged separately, never self-healing). A peer that comes back within
seconds is being torn down by the first two, and on current builds both are shaped by the peer's own silence or link
death — the trigger is the peer's side:

- **Peer-side silence (device sleep / power management).** The peer's client stops sending `ControlPing`s — the OS
  froze the app (Doze / vendor battery management), the Wi-Fi radio power-saved, or the network suspended. The presence
  reaper evicts it 45–60 s after its last frame (`presence: node=<8-hex> silent for over 45s — evicted, control
  connection closed`, debug, server store) and closes the socket; when the peer wakes, its supervisor sees the close (or
  its own dead-link deadline) and re-registers. The cycle repeats as often as the peer sleeps.
- **Half-open link / network handover.** The peer's TCP control path dies without a FIN (NAT/conntrack timeout, the AP
  drops the association) or the device's default network changes. The client's dead-link check fires after 60 s without
  a reply, or the platform force-reconnects on a network change (Android `OnLost` → `Engine.ForceReconnect`,
  `OnAvailable` → `Engine.WakeReconnect`); the server sees the old socket's EOF and evicts, then the re-registration
  rejoins. A peer whose network handovers every ~60 s flaps once per handover.
- **Peer process restart.** The peer's client process is killed — a vendor process killer, or the [hang watchdog](../features/observability/hang-watchdog.md)
  on a sustained stall — and its supervisor restarts it: the dead process's socket EOF evicts it, the restart
  re-registers.

The control heartbeat runs on an **unconditional fixed cadence** (15 s, monotonic — a received `PeerJoined`/`PeerLeft`
broadcast never pushes the next ping out), so a peer receiving a presence storm still pings and is never reaped for
silence; the reaper only evicts a peer that genuinely stopped sending. The full heartbeat / dead-link / reconnect
mechanics (capped 1→300 s backoff, monotonic clocks) are [node-agent — Heartbeat & reconnect](../core/node-agent.md#heartbeat--reconnect-control-channel).

## Build floor

Every client must run a **current build** — one whose control heartbeat pings on the unconditional cadence above. A
build whose heartbeat fires only during silence lets any fast-flapping member's broadcast storm starve the quiet
members' pings, and the presence reaper then cycles every quiet member every ~60 s **in lockstep** (every member EXCEPT
the one flapping faster than the cadence). Upgrade before troubleshooting anything else; the lockstep-across-all-members
signature is the tell of such a build, and the [incident log analysis](incident-log-analysis.md) caveat names it.

## Operator steps on the flapping peer

The trigger is the peer's own side, so the remedy is on the peer:

1. **Unrestricted battery / background.** Give the idnet app unrestricted battery behaviour (on MIUI/HyperOS:
   Settings → Apps → idnet → Battery saver → Unrestricted; enable Autostart where the device offers it). Vendor power
   management that freezes the app is the most common cause of the 45–60 s silence the presence reaper evicts on.
2. **Wi-Fi power save off where exposed.** If the device or driver exposes a Wi-Fi power-save / "keep Wi-Fi on during
   sleep" setting, turn it off — a radio that power-saves into a half-open association produces the 60 s dead-link
   reconnects.
3. **Keep the foreground VPN service alive.** The Android client runs as a foreground `VpnService`; do not force-stop it
   and do not exclude it from the deep-sleep allowlist. The service is what keeps the control link redialling.

## Deciding which mechanism fired

Use the [incident log analysis](incident-log-analysis.md) workflow — note the peer's UTC window, search the same window
on the server admin Logs page (debug level) — and read the deciding lines:

- Server store, `presence: node=<8-hex> silent for over 45s — evicted, control connection closed` landing 45–60 s after
  the peer's last sent frame → the peer was **reaped as silent**: device sleep / power management (step 1).
- A bare `tcp: <remote> closed node=<8-hex>` with **no** `presence:` line → the peer's own socket closed first:
  network-side drop, or the client's dead-link / handover reconnect.
- The peer's own log: `control link lost (no-reply: no control reply for 60s (half-open link))…` → half-open link
  (step 2); `control link lost (server-closed: server closed the control connection (clean EOF))…` → the server reaped
  and closed it (step 1).
- A `hang watchdog: the process looks hung — …` line before the peer's exit, or a service-restart line → process
  restart.

## If the flap persists after the remedies

The mechanism space above is exhaustive for current builds — what remains is a specific device or network fault. Capture,
over a window that shows the flap:

- the server admin Logs at **debug** for the peer's node id (its `presence:` and `tcp: … closed` lines with UTC times),
- the peer's own client log for the same window (its `control link lost …` reason and any `hang watchdog` line),
- whether ANY other member flaps in the same window — lockstep ⇒ re-check the build floor.

Re-run the deciding procedure against the captured window. A flap that survives unrestricted battery, a current build
and a stable network is a device-specific fault (a failing Wi-Fi adapter, a vendor kernel killer) — the captured window
is what names it.
