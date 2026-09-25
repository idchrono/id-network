---
type: feature
status: completed
created: 2026-09-24
---

# In-Session Auto-Reconnect After Network Disruption

## Status: Completed (2026-09-25 — 923bde4)

## Summary

When the network drops and comes back while a client is running, the mesh session should restore itself without user action. The Core `MeshNode` supervisor already auto-reconnects the TCP control link (1s→30s capped backoff, unbounded), and Android additionally force-reconnects on default-network change — but the app-layer session can still die silently: the TUN pump task is fire-and-forget in `MeshNode.StartAsync` and a dead TUN fd (EOF/EBADF) just ends the read loop with no observer, and on Android the overlay IP is fixed at `Builder.Establish()` time, so an IP reassignment after a server restart leaves the tunnel on a dead address. This plan makes both `IdNet.Droid` and `IdNet.Client` detect session-level death (TUN pump exit, overlay IP reassignment) and re-establish the tunnel with the same config, with bounded retries: up to 10 attempts, exponential backoff capped at 30s, then a visible "reconnect failed — press Connect" state.

## Context

- Already working (no changes): control-link auto-reconnect in `MeshNode.ControlSupervisorAsync` (src/IdNet.Core/MeshNode.cs:741) with `LinkLost`/`LinkRestored` events; `ForceReconnect()` (MeshNode.cs:739) called from the Android `NetworkCallback` on default-network change (src/IdNet.Droid/IdNetVpnService.cs:370); desktop overlay-IP reassignment watch reconfiguring the interface (src/IdNet.Client/Engine.cs:419, single mode only).
- Gap 1 (both clients): `MeshNode.StartAsync` discards the pump task (`_ = Task.Run(...)` at MeshNode.cs:258). `AndroidTun.RunAsync` exits on EOF (src/IdNet.Droid/AndroidTun.cs:37) and `LinuxTun.ReaderLoop` exits on `read() < 0` (src/IdNet.Core/Tun.cs:129); `DeferredTun.RunAsync` propagates the inner exit. Nobody observes the exit — the node keeps "running" with a dead tunnel and app traffic blackholes silently. On Android this is exactly what happens when the system tears the VPN down (Wi-Fi↔LTE handover, airplane mode); on desktop it happens when the TUN device goes away (interface reset).
- Gap 2 (Android only): the VpnService address is set once at `Establish()`; a server restart resets its IP allocation counter, so re-registration assigns a NEW overlay IP while the phone tunnel keeps the old one → the mesh is broken until a manual disconnect/reconnect. The desktop handles the same event by reconfiguring the interface — in single mode only (Engine.cs:419); its chain pump has no such watch today, so a desktop chain also breaks on reassignment until a manual reconnect. Android has no equivalent at all because the VpnService address cannot change in place.
- Scope decisions (confirmed with the user): **in-session only** — no auto-connect after process death or machine restart; **bounded retry count** — ~10 attempts / a few minutes, then stop and surface an error.
- The last-used connection target is already retained in-process: Droid keeps `_activeCfg`/`_activeChainCfg` on the service instance (added with the runtime DNS rebuild, 754bd98 — set at connect start IdNetVpnService.cs:96-97/163-164, cleared on teardown :446; `ConnectionConfig`/`ChainConnectionConfig` records at :480-482); desktop keeps `ConnectParams` (Engine.cs:14) in the immutable `Session.Params` (Engine.cs:30). Re-establishment reuses these.
- Related completed plan: `plans/archive/features/android-chain-connection.md` — its AC "network change triggers full chain reconnect" refers to the existing `ForceReconnect` path; this plan's re-establishment loop must cover chains on both clients as well.

## Scope

**Included:**
- Core: expose the TUN pump task on `MeshNode` so hosts can observe a non-cancellation pump exit (the tunnel-died signal). No other Core behavior changes.
- Droid `IdNetVpnService`:
  - Detect TUN pump death → re-establish the session with the same `ConnectionConfig` (single) or `ChainConnectionConfig` (chain) via the existing full connect flow.
  - Watch for overlay IP reassignment (hop 0's IP on the VpnService; either hop in chain mode) → full re-establishment.
  - Bounded re-establishment loop: 10 attempts, backoff 1s→2s→…→30s capped; on exhaustion → state down + notification "reconnect failed — press Connect".
  - Attempt counter resets on a successful (re)connect and, while the loop is armed, when a new default network becomes available (`NetworkCallback.OnAvailable`).
  - A user Disconnect at any point cancels the loop; a user Connect supersedes it.
- Desktop `Engine`:
  - Detect TUN pump death on any session (single or chain hop) → re-establish with the captured `ConnectParams`/hop list (tear down + `Connect`/`ConnectChain`), same bounded loop, counter resets when the re-established session reaches Connected.
  - On exhaustion → state Idle, status "error: reconnect failed after 10 attempts — press Connect".
  - Control-link flaps keep flowing through the existing Core supervisor (unchanged); overlay IP reassignment keeps using the existing interface-reconfigure path (unchanged) — single mode only; a desktop **chain** session still breaks on reassignment (no watch today), unchanged here.

**Excluded:**
- Auto-connect after process death / machine restart (explicitly out of scope).
- Control-link auto-reconnect — already handled by the Core supervisor (unbounded, unchanged).
- Linux network-change detection (netlink) for the desktop — dead-link detection stays at the existing 60s no-reply timeout.
- Reconnecting a *first-time* connect that failed (user pressed Connect with no network) — in-session scope starts from an established session.
- Desktop chain-mode IP-reassignment recovery — no reassignment watch exists there today (see Gap 2); the desktop loop arms on pump death only.
- Server-side changes.

## Acceptance Criteria

- [ ] Droid: the system tears the VPN down mid-session (tun EOF) → the app detects it, re-establishes the tunnel with the same profile; the notification shows "reconnecting…" then "connected — {ip}" without user action.
- [ ] Droid: a server restart reassigns the overlay IP → the tunnel is re-established with the new IP automatically (no manual disconnect/reconnect).
- [ ] Droid chain: death of either hop (tun EOF or IP reassignment) → the whole chain re-establishes from the same chain config.
- [ ] Droid: 10 consecutive failed re-establishments (server unreachable) → the loop stops, notification "reconnect failed after 10 attempts — press Connect", state down.
- [ ] Droid: a new default network becomes available while the loop is armed → the attempt counter resets and re-establishment is tried again.
- [ ] Droid: user Disconnect while the loop is running → the loop cancels immediately, no further attempts, no notification spam; a subsequent user Connect behaves exactly as before.
- [ ] Desktop: the TUN device dies mid-session (fd read error) → the engine detects it, re-establishes the session with the same params; status "reconnecting…" then "connected — {ip}".
- [ ] Desktop chain: TUN pump death on any hop → the whole chain re-establishes.
- [ ] Desktop: 10 consecutive failed re-establishments → state Idle, status "error: reconnect failed after 10 attempts — press Connect".
- [ ] Short network flaps behave as before: the Core supervisor reconnects the control link, `LinkLost`/`LinkRestored` are still recorded in stats — no regression.
- [ ] No reconnect loop survives an intentional Disconnect on either client; the re-establishment counter cannot be exhausted by a loop that keeps getting re-armed by session deaths alone (one 10-attempt budget per failure sequence, reset only by a Connected state that held).
- [ ] Build + existing tests pass on both projects; the pump-exit → re-establish path is covered by a Core/Engine-level test using a `LoopbackTun` (dispose mid-session simulates the death).

## Approach

### 1. Core: make the TUN pump death observable

`MeshNode.StartAsync` (MeshNode.cs:243) currently discards the pump task (the `_ = Task.Run(...)` at :258). Expose it:

```csharp
public Task? TunPump; // assigned in StartAsync when the pump task is created
```

Hosts observe `Task.WhenAny(node.TunPump, …)` or a continuation; a pump exit while the node's CTS is not cancelled = tunnel death. `DeferredTun`/`LoopbackTun` propagate inner exits, so both Android paths and the chain hop-1 pair are covered by the same signal. No other Core changes.

### 2. Droid: re-establishment supervisor in `IdNetVpnService`

The last-used config is already kept on the instance: `_activeCfg` / `_activeChainCfg` (IdNetVpnService.cs:36/44) are set at connect start (:96-97/:163-164), cleared on teardown (:446), and already reused by the DNS tunnel rebuild (`RebuildSingleTunnelForDnsAsync`/`RebuildChainTunnelForDnsAsync`, :289-347) — the re-establishment loop reuses them as-is. The `PendingConfig`/`PendingChainConfig` statics stay the transport for user-initiated connects only.

A single loop method for both modes:

```
ReestablishLoopAsync:
  while not cancelled:
    try:
      TeardownAsync();  // clean slate (no-op if already down)
      chain? await ConnectChainAsync(_activeChainCfg) : await ConnectAsync(_activeCfg)
      → success (SetState(true) fired): reset attempt counter; return
    catch (OperationCanceledException): return
    catch (ex):
      attempts++
      if attempts > 10: SetState(false); PostNotification("idnet: reconnect failed after 10 attempts — press Connect"); return
      PostNotification($"idnet: reconnecting… (attempt {attempts}/10)")
      await Task.Delay(Backoff(attempts))   // 1,2,4,8,16,30,30,30,30,30 s
```

The loop runs under its own `_reconCts` (so it outlives per-attempt `_cts`), cancelled by: user Stop (`ActionStop`), a new user Connect, and loop completion.

Triggers that arm/start the loop (guarded by a single "loop armed" flag — idempotent):
- **Pump exit**: wired in `ConnectAsync`/`ConnectChainAsync` right after `StartAsync` — continuation on `node.TunPump` (and `_chainNode1.TunPump`) that fires when `!cts.IsCancellationRequested`.
- **IP reassignment watch**: after a successful connect, a 5s-poll task compares `_node.OverlayIp` (chain: also `_chainNode1.OverlayIp`) against the IP baked into the VpnService at Establish time; a mismatch → `TeardownAsync()` + arm the loop.
- **Network re-arm**: the existing `NetworkCallback`'s `OnAvailable` path, when the loop is armed and the tunnel is down, resets `attempts = 0` and pokes the loop (the counter reset is what makes outages longer than the ~3-minute retry budget recoverable — see Risks).

`ConnectAsync`/`ConnectChainAsync` refactor: extract the failure presentation out of the connect body — a user-initiated failure keeps today's "failed — {msg}" notification, a loop-initiated failure is surfaced by the loop's own "reconnecting…" notification. The connect body itself stays re-entrant (it already is: each run builds fresh CTS/tun/node).

### 3. Desktop: the same supervisor in `Engine`

Capture the params from the dying session before teardown (`Session.Params` is an immutable record — safe to hold): single → `ConnectParams`, chain → `List<ConnectParams>` + chain flags.

In `PumpAsync`/`PumpChainAsync`, after `s.Node.StartAsync(ct)` is started, wire a continuation on `s.Node.TunPump` that, on non-cancellation exit, invokes a shared `ReconnectAsync`:

```
ReconnectAsync(capturedParams or hops):
  for attempt in 1..10:
    State = Connecting; Status = $"reconnecting… (attempt {attempt}/10)"; FireStateChanged()
    err = Connect(params)            // or ConnectChain(hops)
    if err is null: return           // a live session is running; its own pump-continuation
                                     // will re-arm ReconnectAsync if it dies again
    await Task.Delay(Backoff(attempt))
  State = Idle; Status = "error: reconnect failed after 10 attempts — press Connect"; FireStateChanged()
```

Exhaustion accounting: a shared `_reconAttempts` counter on the Engine, incremented on every re-establishment trigger, reset when a session reaches `TunnelState.Connected` (PumpAsync/PumpChainAsync set that) — so a session that starts and dies immediately cannot mint fresh 10-attempt windows forever. The loop's CTS is cancelled by `DisconnectAsync`/`Shutdown` (user intent) and by a new user `Connect`.

No network re-arm on desktop (no network event source); a network outage longer than the ~3-minute retry budget ends in the visible error state — the user presses Connect.

### 4. Shared retry schedule

Backoff 1s, 2s, 4s, 8s, 16s, then 30s capped; max 10 attempts (≈3 minutes of trying). Put the schedule in one place in Core (e.g. `MeshNode.ReconnectBackoff(int attempt)` / `MeshNode.MaxReconnectAttempts`) so both clients stay in sync.

## Risks & Open Questions

- **Droid counter reset on `OnAvailable` (needs sign-off):** the user chose bounded retries; resetting the counter on each new default network means a permanently-failing config (bad PSK) on a flapping Wi-Fi↔LTE link keeps getting fresh 10-attempt windows. Decision taken in this draft: reset only when the loop is ARMED (tunnel died mid-session), never for a first-time connect — a bad-PSK mid-session re-establish still gets at most 10 fresh windows per network switch. Confirm acceptable.
- **Full-tunnel gap between attempts:** both clients tear the tunnel down between re-establishment attempts, so full-tunnel traffic has no route for the backoff window (same as a manual reconnect). Acceptable; note it in the release notes.
- **Droid IP-reassignment watch while the control link is down:** `OverlayIp` only updates on (re)registration, so the watch cannot fire on a stale value before the link is back — no false positives, but recovery ordering is: supervisor re-registers → IP changes → watch fires → re-establish. Correct, but the re-establishment duplicates the registration work of the supervisor's reconnect (acceptable: the old tunnel is useless anyway).
- **Loop vs user Connect race (Droid):** the "connection already active — restarting" path (IdNetVpnService.cs:76) must cancel `_reconCts` and swap `_activeCfg` under the existing `_startGate`; the loop must re-check the flag after each `Task.Delay` (a cancelled delay must abort, not loop once more).
- **Desktop stats noise:** each re-establishment creates a fresh `MeshNode` → a `SessionEnded`/`SessionStarted` pair in stats.json. Decision taken: record them with a distinguishable end reason (e.g. "tunnel lost") so the session list stays honest; confirm.
- **Desktop has no re-arm:** systemd-managed headless deployments (see `container-deploy`) will need a manual Connect after an outage > ~3 min. A netlink-based re-arm is a plausible follow-up, out of scope here.
- **Testability:** Droid service paths are emulator/manual-QA only; the pump-exit → re-establish logic is testable at the Core/Engine level with `LoopbackTun` (dispose = death) — put the retry/counter logic in testable methods, not inline in the service.
