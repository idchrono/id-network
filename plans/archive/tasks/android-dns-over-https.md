# Android DNS-over-HTTPS

## Status: Completed (2026-09-22 — commit c34e51f)

## Context

The DoH feature shipped for the desktop client (plan dns-over-https, commit 5245094): a `DohClient` in
`IdNet.Core` (RFC 8484) plus a local resolver that answers foreign names over it with a plain-UDP fallback.
The Android client (`IdNet.Droid`) reuses `IdNet.Core` unchanged, so the same capability is wanted there —
with Android-specific mechanics: there is no loopback UDP socket to bind (no root), the phone's DNS is
hijacked by `VpnService.Builder.AddDnsServer(...)`, and egress routing is `VpnService.Protect()` instead of
Linux SO_MARK policy routing.

## Items

### 1. Core: `TunDnsResponder` — answer the phone's DNS on the VPN tunnel fd

With DoH enabled the service declares `127.0.0.1` as the platform DNS server; the phone's queries then arrive
as ordinary IPv4 UDP/53→127.0.0.1 packets on the tunnel descriptor. A new Core responder consumes those from
`AndroidTun`'s read loop and answers them off-thread:

- `*.idnet` zone from the live mesh peers (`MeshDeviceDirectory` — moved into Core for sharing)
- the pinned DoH provider host from a pre-resolved cache (recursion guard, below)
- foreign names over `DohClient`, falling back to plain UDP against the profile's resolvers, then SERVFAIL
- `TunIp` codec: parse the IP/UDP envelope, build replies with computed IPv4 + UDP checksums (the kernel
  validates them on delivery)

**Files:** `src/IdNet.Core/TunDnsResponder.cs` (new), `src/IdNet.Core/MeshDeviceDirectory.cs` (moved from
`IdNet.Desktop/Engine.cs`), `src/IdNet.Core/DohClient.cs` (move `DohOptions` into Core)

### 2. Core: `DohClient` platform-bypass seam + real-connect fix

- `protectSocket` seam: called on **Direct**-route sockets before they connect — Android passes
  `VpnService.Protect((int)socket.Handle)`; null on Linux (SO_MARK does the job there).
- `ConnectAsync` fix: with a custom `SocketsHttpHandler.ConnectCallback` the framework skips its own DNS pass
  and hands the callback an unresolved endpoint (family `Unspecified`), so the client now resolves the host
  itself (and tries each resolved address). The old code built `Socket(AddressFamily.Unspecified, ...)` —
  EPROTONOSUPPORT on any real connect; the injected-handler tests never exercised it.

**Files:** `src/IdNet.Core/DohClient.cs`

### 3. Droid: profile fields + edit UI + connect validation

`Profile` gains `DohEnabled` / `DohUrl` / `DohRoute` (JSON-persisted, old profiles default off). The profile
editor gains a DoH block (provider preset spinner — Cloudflare/Google/AdGuard/custom — endpoint field,
direct/tunnel route spinner), gated by the checkbox and validated as an absolute http(s) URL. `MainActivity`
re-validates at Connect and passes `Core.DohOptions` in `ConnectionConfig` (null in proxy mode — no VPN,
nothing to intercept).

**Files:** `src/IdNet.Droid/ProfileStore.cs`, `ProfileEditActivity.cs`, `MainActivity.cs`

### 4. Droid: service wiring

`IdNetVpnService.ConnectAsync`: pre-resolve the provider host over the ordinary network BEFORE `Establish()`
(kicked off to overlap registration; 5 s cap) and pin it into the responder — after Establish the system
resolver IS 127.0.0.1, so in full-tunnel mode the provider's own name would otherwise resolve through this
very responder and recurse. The `DohClient` is built with the `protectSocket` seam (direct egress) and the
route from the profile; `AndroidTun` takes the consume callback; split mode declares a `127.0.0.1/32` route
so the queries reach the tunnel. Teardown disposes the responder before the node.

**Files:** `src/IdNet.Droid/IdNetVpnService.cs` (`ConnectionConfig.Doh`, DoH setup, teardown),
`src/IdNet.Droid/AndroidTun.cs` (consume callback)

### 5. Tests + docs

Core unit tests: `TunDnsResponderTests` (codec + checksums, zone/NXDOMAIN/DoH/fallback/SERVFAIL, pinned-host
recursion guard, FORMERR, mesh-traffic pass-through), `DohClient` protector test against a real loopback TCP
listener (Direct protects, Tunnel does not). Docs: `knowledge-base/android-client.md` DoH section.

**Files:** `tests/IdNet.Tests/TunDnsResponderTests.cs` (new), `tests/IdNet.Tests/DohClientTests.cs`

## Verification

- `dotnet test IdNet.slnx` — full suite green (362/362 at implementation time, up from 347).
- `export ANDROID_HOME=$HOME/Android && dotnet build src/IdNet.Droid -c Release` — compile check (the project
  is outside `IdNet.slnx`); device testing (VPN + DoH end-to-end) is manual, as with other Droid changes.
