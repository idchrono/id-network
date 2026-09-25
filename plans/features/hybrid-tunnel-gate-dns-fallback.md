---
type: feature
status: draft
created: 2026-09-24
---

# Hybrid Tunnel Gate + DNS Fallback

## Summary

When the coordination server is unreachable, IdNet.Droid hangs on "connecting…" for up to ~100s (default .NET TCP timeout) before failing, during which the user perceives the network as broken. After a successful connect, if the tunnel DNS endpoint becomes unreachable, all name resolution silently fails with no fallback. This plan implements a hybrid approach: (1) gate the VPN/tunnel activation behind a 10-second connection timeout so the network only switches to the tunnel when it actually works, and (2) add runtime DNS health-checking (every 60s) that falls back to local/system DNS when the tunnel resolver is down and auto-restores it when it comes back — on both IdNet.Droid and IdNet.Client.

## Context

- **Current connect flow (Droid):** `IdNetVpnService.ConnectAsync` calls `_node.StartAsync(ct)` (line 117), which internally dials TCP via `ConnectAndRegisterAsync` (MeshNode.cs:689). The TCP dial has NO explicit timeout — it relies on the OS/.NET default (~100s for SYN blackhole). Only after successful registration does `builder.Establish()` activate the VPN (line 140). So the VPN itself doesn't break networking during a failed connect, but the user stares at "connecting…" for a very long time with no feedback.
- **Current connect flow (Desktop):** `Engine.PumpAsync` fires `StartAsync` fire-and-forget (line 351), then waits up to 15s for an overlay IP via `WaitForOverlayIpAsync`. If registration never completes, the 15s timeout fires and the session fails. Better than Droid, but still no explicit TCP dial timeout.
- **DNS on Droid:** The server-provided DNS endpoint is baked into `VpnService.Builder.AddDnsServer(dnsEp.Ip)` at connect time (line 129) and hot-swapped via `RebuildSingleTunnelForDnsAsync` on `DnsPolicyChanged`. There is zero reachability checking — if the gateway's DNS listener is down, Android's resolver sends queries into the void. No fallback to system DNS exists.
- **DNS on Desktop:** `EnsureLocalDns` (Engine.cs:299) builds a local `DnsServer` on 127.0.0.1:5353 that forwards foreign names to the mesh gateway per the server's DNS policy. The `DnsServer` itself has upstream retry/backoff (DnsServer.cs:444, 5s forward timeout), but there is no health-check loop and no fallback to system resolv.conf when the tunnel upstream is persistently dead.
- **Existing related plans:** `auto-reconnect.md` covers in-session TUN-pump death and IP reassignment recovery (orthogonal — this plan covers pre-connect timeout and DNS health). `server-controlled-dns` (archived) established the server-as-DNS-authority model. `dns-improvements` (archived) added DoH fallback on the server side.
- **Key constraint (Droid):** Android's `VpnService.Builder.AddDnsServer` accepts only an IP, not a port. Non-53 ports already don't work (logged as NOTE at line 132). The health-check must use raw UDP to port 53 through a protected socket.
- **Key constraint (Desktop):** The local `DnsServer` binds 127.0.0.1:5353 and uses iptables `DnsRedirect` to capture system DNS. Falling back means either stopping the redirect (letting system DNS handle everything) or switching the `DnsServer`'s upstream to system resolvers.

## Scope

**Included:**
- Core (`MeshNode`): add a `ProbeDnsAsync(DnsEndpoint ep, TimeSpan timeout, CancellationToken ct)` method that sends a minimal DNS query (A record for `.`) to the endpoint via a protected UDP socket and returns success/failure. Reuses the existing `ProtectSocket` callback.
- Core (`MeshNode.Options`): add optional `TimeSpan? ConnectTimeout` (default null = OS default). Applied in `ConnectAndRegisterAsync` as a linked CTS wrapping the TCP dial + register read.
- Droid (`IdNetVpnService`):
 - Pass `ConnectTimeout = 10s` in `MeshNode.Options`.
   - On connect timeout: immediate teardown + user-friendly notification ("server did not respond within 10s").
   - After successful connect: start a background `DnsHealthCheckLoop` (60s interval) that probes `_node.Dns` via `MeshNode.ProbeDnsAsync`. When probe fails → rebuild tunnel WITHOUT `AddDnsServer` + log "dns: tunnel resolver unreachable, using system DNS". When probe succeeds after previous failure → rebuild tunnel WITH `AddDnsServer` + log "dns: tunnel resolver restored".
   - Track DNS health state (`_dnsHealthy: bool`) to avoid redundant rebuilds. A runtime exit-node switch pushes a new per-client `DnsPolicy`, which resets the health state and re-probes the selected gateway's endpoint (existing `OnDnsPolicyChanged` path).
- Desktop (`Engine`):
  - Pass `ConnectTimeout = 10s` in `MeshNode.Options`.
   - After successful connect: start a background DNS health-check loop (60s interval) inside `PumpAsync`. Probe via `MeshNode.ProbeDnsAsync`. When probe fails → stop `DnsRedirect` (system DNS takes over) + log. When probe succeeds after failure → restart `DnsRedirect` + log.
  - Track DNS health state on the `Session`.
- Logging: all DNS state transitions logged via existing `AppLog.Add` / `Diag` channels.

**Excluded:**
- Changing the server-side DNS behavior.
- Modifying the control-plane reconnect logic (already handled by `ControlSupervisorAsync`).
- Auto-reconnect on TUN death / IP reassignment (covered by `auto-reconnect.md`).
- Per-profile configurable timeouts or health-check intervals (hardcoded for now).
- IPv6 DNS probing.
- UI indicators for DNS fallback state (notification/log only for now).

## Acceptance Criteria

- [ ] Droid: connecting to an unreachable server fails within 10 seconds with a clear notification ("server did not respond within 10s"), not after ~100s of silence.
- [ ] Droid: after a successful connect, if the tunnel DNS becomes unreachable, the app detects it within 60s, logs "dns: tunnel resolver unreachable, using system DNS", rebuilds the tunnel without `AddDnsServer`, and apps can resolve names via system DNS.
- [ ] Droid: when the tunnel DNS recovers, the app detects it within 60s, logs "dns: tunnel resolver restored", rebuilds the tunnel with `AddDnsServer`, and DNS flows through the tunnel again.
- [ ] Exit-node switch at runtime re-targets the health check: after `SetPreferredGateway`, the loop probes the newly selected gateway's DNS endpoint (via the pushed per-client `DnsPolicy`) and falls back/restores against it.
- [ ] Desktop: connecting to an unreachable server fails within 10 seconds (the existing 15s `WaitForOverlayIpAsync` timeout is reduced to align, or the TCP-level timeout fires first).
- [ ] Desktop: after a successful connect, if the tunnel DNS upstream becomes unreachable, the app detects it within 60s, stops `DnsRedirect` (system DNS takes over), and logs the transition.
- [ ] Desktop: when the tunnel DNS upstream recovers, the app restores `DnsRedirect` and logs the transition.
- [ ] No redundant tunnel rebuilds: if DNS is already known-healthy and the probe succeeds, no rebuild occurs. If DNS is already known-unhealthy and the probe fails, no rebuild occurs.
- [ ] DNS health-check loop cancels cleanly on disconnect/teardown (no leaked tasks).
- [ ] Build passes on both projects; `MeshNode.ProbeDnsAsync` covered by a unit test (mock UDP endpoint that responds / times out).

## Approach

### 1. Core: `MeshNode.ProbeDnsAsync`

Add a static or instance method to `MeshNode`:

```csharp
/// <summary>Sends a minimal DNS A-query for "." to the given endpoint via a short-lived
/// protected UDP socket. Returns true if a valid DNS response arrives within timeout.</summary>
public async Task<bool> ProbeDnsAsync(DnsEndpoint ep, TimeSpan timeout, CancellationToken ct)
{
    using var udp = new UdpClient(AddressFamily.InterNetwork);
    _opt.ProtectSocket?.Invoke(udp.Client); // exempt from VPN on Android
    if (_opt.FullTunnel && OperatingSystem.IsLinux()) TryMark(udp.Client);

    var query = BuildMinimalDnsQuery(); // 12-byte header + QNAME="." QTYPE=A QCLASS=IN
    var dest = new IPEndPoint(IPAddress.Parse(ep.Ip), ep.Port == 0 ? 53 : ep.Port);

    using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    probeCts.CancelAfter(timeout);
    try
    {
        await udp.SendAsync(query, dest, probeCts.Token).ConfigureAwait(false);
        var receiveTask = udp.ReceiveAsync(probeCts.Token);
        var result = await receiveTask.ConfigureAwait(false);
        return result.Buffer.Length >= 12; // any valid DNS response
    }
    catch (OperationCanceledException) { return false; }
    catch (SocketException) { return false; }
}
```

The probe uses its own ephemeral socket (not the data-plane `_udp`) to avoid interfering with mesh traffic. The `ProtectSocket` callback ensures it bypasses the VPN on Android. Timeout is caller-supplied (2s for health-checks, configurable).

### 2. Core: `ConnectTimeout` in `MeshNode.Options`

Add `TimeSpan? ConnectTimeout = null` to `Options`. In `ConnectAndRegisterAsync` (MeshNode.cs:689), wrap the entire dial+register in a linked CTS:

```csharp
using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
if (_opt.ConnectTimeout is { } t) connectCts.CancelAfter(t);
try
{
    await control.ConnectAsync(_opt.ServerControlTcp, connectCts.Token).ConfigureAwait(false);
    // ... register + read response (existing code, using connectCts.Token) ...
}
catch (OperationCanceledException) when (!ct.IsCancellationRequested)
{
    throw new TimeoutException($"connection timed out after {_opt.ConnectTimeout}");
}
```

This replaces the current 10s response-only timeout (line 708) with a unified dial+register budget. The existing `responseTimeout` can be removed since `connectCts` now covers both phases.

### 3. Droid: connect timeout wiring

In `ConnectAsync` (IdNetVpnService.cs), pass `ConnectTimeout: TimeSpan.FromSeconds(10)` in the `MeshNode.Options` constructor.

The existing catch block (line 151) already handles exceptions → `TeardownAsync` + notification. The `TimeoutException` from step 2 will flow through `FriendlyError` (line 349) — add a case for it:

```csharp
if (ex is TimeoutException)
    return $"server did not respond within 10s — check it is running and reachable";
```

### 4. Droid: DNS health-check loop

Add fields to `IdNetVpnService`:

```csharp
private volatile bool _dnsHealthy = true;
private CancellationTokenSource? _dnsHealthCts;
```

After successful connect (after `SetState(true, ip)` at line 147), start the loop:

```csharp
_dnsHealthCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
_ = Task.Run(() => DnsHealthCheckLoopAsync(_dnsHealthCts.Token));
```

The loop:

```csharp
private async Task DnsHealthCheckLoopAsync(CancellationToken ct)
{
    while (!ct.IsCancellationRequested)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        var dns = _node?.Dns;
        if (dns is null) continue; // no server DNS to probe

        var ok = await _node!.ProbeDnsAsync(dns, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);

        if (ok && !_dnsHealthy)
        {
            AppLog.Add("dns: tunnel resolver restored — rebuilding tunnel with DNS");
            _dnsHealthy = true;
            await RebuildTunnelForDnsAsync(dns).ConfigureAwait(false);
        }
        else if (!ok && _dnsHealthy)
        {
            AppLog.Add("dns: tunnel resolver unreachable — rebuilding tunnel without DNS (system DNS active)");
            _dnsHealthy = false;
            await RebuildTunnelForDnsAsync(null).ConfigureAwait(false);
        }
        // else: state unchanged, no rebuild
    }
}
```

Exit-node selection: the loop always probes whatever endpoint `DnsPolicyChanged` last set on `_node.Dns`, so a runtime gateway switch is picked up without extra wiring.

On teardown (`TeardownAsync`), cancel `_dnsHealthCts` (it's linked to `_cts`, so cancellation propagates automatically).

### 5. Desktop: connect timeout wiring

In `Engine.Connect`, pass `ConnectTimeout: TimeSpan.FromSeconds(10)` in `MeshNode.Options`.

Reduce `WaitForOverlayIpAsync` timeout from 15s to 10s (called inside `PumpAsync`) to align — the TCP timeout will fire first in most cases, but this is the backstop.

### 6. Desktop: DNS health-check loop

Add a `_dnsHealthy` field to `Session`. Inside `PumpAsync`, after `EnsureLocalDns` (line 413), start a background loop:

```csharp
_ = Task.Run(() => DnsHealthCheckLoopAsync(s, ct), ct);
```

The loop probes `s.Node.Dns` every 60s. On failure when healthy → call `DnsRedirect.Remove()` + log. On success when unhealthy → call `EnsureLocalDns(s, s.Node.Dns)` to rebuild + reinstall redirect + log.

The loop probes whatever upstream `EnsureLocalDns` last installed, so a runtime exit-node switch (new per-client `DnsPolicy`) is picked up automatically — no separate wiring needed.

### 7. Avoiding redundant rebuilds

The `_dnsHealthy` flag gates rebuilds. Initial state is `true` (assumed healthy at connect time since registration succeeded). The first probe failure triggers the fallback; subsequent failures are no-ops. The first probe success after fallback triggers restoration; subsequent successes are no-ops.

On `DnsPolicyChanged` (server pushes a new endpoint), reset `_dnsHealthy = true` and rebuild immediately (existing behavior). The health-check loop continues probing the new endpoint.

## Risks & Open Questions

- **Probe socket lifecycle:** each probe creates and disposes a UDP socket. At 60s intervals this is negligible, but on Android each `Protect()` call is a JNI crossing. Acceptable overhead.
- **False negatives:** a DNS server that drops queries for "." but answers real domains would trigger a false fallback. Mitigation: use a well-known domain like `a.root-servers.net` instead of ".". Or send a real A query for a stable domain. Decision: use `.` (root zone) — universally answered by any compliant resolver.
- **Race between DnsPolicyChanged and health-check:** if the server pushes a new DNS endpoint while the health-check is mid-probe, the probe targets the old endpoint. The `DnsPolicyChanged` handler resets `_dnsHealthy = true` and rebuilds, so the next health-check iteration probes the new endpoint. Acceptable transient.
- **Desktop DnsRedirect removal/restoration:** `DnsRedirect.Remove()` is idempotent (iptables chain deletion). `DnsRedirect.Install()` may fail if the chain already exists partially. The existing `EnsureLocalDns` already handles this via try/catch. No new risk.
- **Full-tunnel + DNS fallback interaction:** when DNS falls back to system DNS on a full-tunnel Droid config, the system DNS servers are outside the tunnel. Android's VpnService should route DNS queries outside the tunnel when no `AddDnsServer` is set, even in full-tunnel mode. Verify this behavior on target Android versions. If not, add explicit routes for the system DNS IPs.
- **Test coverage for ProbeDnsAsync:** needs a mock UDP server. Use `UdpClient` on localhost with a random port. Test both success (valid response) and timeout (no response) paths.
- **Interaction with auto-reconnect:** the completed in-session auto-reconnect feature (`ReestablishLoopAsync` on Droid / `Engine.ReconnectAsync` on desktop) tears down and reconnects. The DNS health-check loop must be cancelled during re-establishment (it's linked to `_cts`, which is cancelled in `TeardownAsync`). After re-establishment, a fresh health-check loop starts. No conflict.
