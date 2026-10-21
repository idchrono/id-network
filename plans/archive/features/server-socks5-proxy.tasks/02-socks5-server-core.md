# 02 — Socks5Server + destination filter in IdNet.Core

**Status:** done
**Depends on:** 01
**Plan:** [Server SOCKS5 Proxy on the Mesh IP (+ inbound source-IP anti-spoofing)](../server-socks5-proxy.md)

## Description

Plan Approach step 2. Model on `src/IdNet.Core/Net/PortForwarder.cs` (accept loop, relay, limits, `IsOverlaySource`, loopback test hook).

- NEW `src/IdNet.Core/Net/Socks5Server.cs` (`IAsyncDisposable`). Ctor inputs: bind `IPEndPoint`; `Socks5Options` (defaults: 256 global, 64 per device, 10 s handshake deadline, 1 s failed-auth delay, lockout 5 failures / 60 s → 5 min); `Func<IPAddress, Socks5Peer?> authorizeSource` (device id + name, or null = reject); `Func<string, string, ValueTask<bool>> verifyCredentials`; `Socks5DestinationFilter`; `Action<LogLevel, string>? log`; a loopback test hook.
  Per connection: overlay-source check (skipped by the hook) → lockout check → `authorizeSource` → limits → greeting (only method 0x02; otherwise reply 0x05 0xFF and close) → RFC 1929 (failure: ~1 s delay, reply 0x01 0x01, count toward lockout, close) → request (CONNECT only, else 0x07; ATYP 1/3/4, else 0x08; DOMAINNAME resolved via `Dns.GetHostAddressesAsync`) → filter all resolved addresses, connect to the first allowed one (none → 0x02) → map errors to 0x03/0x04/0x05/0x06 → success reply → one `connect` log line `<device-name> (<src-ip>) → host:port` → bidirectional relay with half-close. Greeting..request run under one deadline.
  Logs: listener started/stopped, one line per successful connect, one warn per lockout; never log passwords.
- NEW `src/IdNet.Core/Net/Socks5DestinationFilter.cs`: deny IPv4 loopback, 0.0.0.0/8, RFC1918, 100.64.0.0/10, 169.254.0.0/16, multicast, 240.0.0.0/4 + broadcast; IPv6 loopback, unspecified, fc00::/7, fe80::/10, multicast; IPv4-mapped/compatible IPv6 checked as IPv4; plus a dynamic `Func<IReadOnlyCollection<IPAddress>> ownAddresses`. Provide a test-only way to allow a loopback echo target.

## Acceptance Criteria

- [ ] `Socks5DestinationFilterTests`: table of allowed/denied addresses incl. IPv4-mapped IPv6 and the own-address set; green.
- [ ] `Socks5ServerTests` green, covering: greeting without 0x02 → 0xFF; good creds → success; bad creds → 0x01 0x01 after ~1 s; lockout after 5 failures (immediate close afterwards); handshake timeout closes; `authorizeSource` null → closed before auth; denied destinations (IP literal, DOMAINNAME `localhost`, IPv4-mapped IPv6) → 0x02; non-CONNECT → 0x07; global and per-device limits; CONNECT relays bytes both ways to a local echo server (via the test filter override); `DisposeAsync` closes active relays. Use short option values in tests to keep them fast.
- [ ] No new NuGet dependency; `dotnet build IdNet.slnx` clean; format check clean for touched files.

## Result

Done (uncommitted).

Changed files (all new; no existing symbol edited, so no GitNexus impact run was needed — `PortForwarder.IsOverlaySource` and `IpV4.IsOverlaySpace` are only called):
- `src/IdNet.Core/Net/Socks5DestinationFilter.cs`: public-internet-only egress filter (IPv4/IPv6 deny classes, IPv4-mapped/compatible/NAT64 judged as IPv4, live own-address set, `ForTests(allow)` override).
- `src/IdNet.Core/Net/Socks5Server.cs`: `Socks5Options` record, `Socks5Peer` record, and `Socks5Server` (`IAsyncDisposable`). Its pipeline is overlay-source → lockout → device gate → global/per-device limits → greeting/RFC 1929/request under one deadline → filter → connect → reply → `connect` log → half-close relay. It exposes `LocalEndPoint` and `ActiveConnections`.
- `tests/IdNet.Tests/Socks5DestinationFilterTests.cs`: address table (incl. IPv4-mapped/compatible/NAT64), own-address set (incl. a scoped IPv6), live own-address refresh, and the test override.
- `tests/IdNet.Tests/Socks5ServerTests.cs`: one test for every acceptance item. It also covers ATYP 0x08, a DOMAINNAME CONNECT that uses the validated address, and the no-password-in-logs check.

Verification:
- `dotnet build IdNet.slnx`: 0 errors, no warnings from the new files.
- `dotnet test tests/IdNet.Tests --filter "FullyQualifiedName~Socks5"`: 67/67 passed, run 4 times, about 0.9 s each.
- `dotnet test tests/IdNet.Tests`: 1245 passed and 6 failed. The 6 failures are exactly the pre-existing baseline (DesiredConnectionSupervisor x2, DesktopWebApi Stats_Idle, EmbeddedExitNode Up_Path, LogsWebApi No_Params, WinNetConfig Best_Route).
- `dotnet format IdNet.slnx whitespace --verify-no-changes --include <4 new files>` and the same with `style`: both clean.
- No csproj changes, so no new NuGet packages.

Deviations and choices:
- The filter also denies deprecated site-local fec0::/10 and judges NAT64 64:ff9b::/96 as its embedded IPv4. This is small hardening against filter bypass.
- Added a `ConnectTimeout` option (default 10 s) for the outbound dial. A dial timeout maps to reply 0x06, as in the plan.
- A failed login is counted toward the lockout before the delay, so parallel guesses still trip it. The lockout is re-checked just before credential verification, so an attempt already in flight is closed once the source is locked.
- The listener starts in the constructor, like `PortForwarder.RuleState`, and a bind failure throws.
- A DNS resolution failure returns reply 0x04.
