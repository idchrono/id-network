# Auto Server Address — the config's "server" is the detected WAN IP, not UI-editable

## Status: Completed (2026-09-22 — commit d0ecd15)

Today the "server host the device dials" is an **editable field** in the add-device modal (`Web/static/app.js:340-341,347,356`); when left empty the server falls back to the HTTP request's `Host` header (`Web/WebServer.cs:155`). The operator has to know (and type) the server's public address, and the Host-header fallback silently breaks behind tunnels/loopback.

**Goal**: the server address in the generated client config is **determined by the server itself as its WAN (public) IP** and shown **read-only** in the web UI. The field disappears from the form; the modal shows the detected address (with a warning when it is only a fallback).

## How the WAN IP is detected

A machine behind NAT cannot read its WAN IP from `NetworkInterface`, so a new `PublicAddress` detector (`src/IdNet.Server/PublicAddress.cs`) holds the best of three sources, by priority:

1. **Pinned** — `--public-ip` / `IDNET_PUBLIC_IP` CLI flag/env. Operator escape hatch for when auto-detection is wrong (VPN, multiple egress IPs, CGNAT). Not a UI control — the "not editable in the interface" requirement stays intact.
2. **HTTP query** — GET an IP-echo service (`https://ifconfig.me/ip`, fallback `https://api.ipify.org`) at startup + a periodic refresh task (~10 min, injectable interval for tests). Works everywhere with egress internet, **including Docker** (the observed-UDP source there is the container IP, see below).
3. **Observed UDP source** — the client's datagram source address as seen by the server (`CoordinationServer.UdpLoopAsync`, `CoordinationServer.cs:452-470`) is by definition the WAN endpoint clients dial. Accepted only when it is a **public IPv4** (`!IsPrivate && !IsLoopback && !IsLinkLocal` — this filters out Docker bridge / LAN IPs and loopback). No egress internet needed, but only exists once at least one device has sent a UDP packet.

Last resort (no pin, no egress, no observed public source): the request `Host` header, as today — but the UI then shows a **yellow warning** that the address was not really detected.

Detector surface:

```csharp
sealed class PublicAddress
{
    string? Current { get; }   // best-known WAN host, or null
    string Source { get; }     // "pin" | "http" | "observed" | "fallback-host" (the last one is per-request, decided in the web layer)
    event Action? Changed;
    void Observe(IPEndPoint from);      // called from the UDP rx loop; dedupes internally
    Task RefreshFromHttpAsync();        // one probe of the URL chain, short timeout
    static PublicAddress Create(string? pinned, HttpClient? http = null, TimeSpan refreshEvery = 10 min);
    void StartRefreshLoop(CancellationToken ct);
}
```

Priority rule: pin > http > observed. A later observed public IP does **not** override a pin or a newer HTTP result; HTTP refresh re-asserts its value on success (dynamic WAN IPs follow along).

## Changes by component

### 1. Server (`src/IdNet.Server`)

**`PublicAddress.cs` (new)** — as above. `HttpClient` with ~5 s timeout per URL, the first 200 with a parseable public IPv4 wins; any failure is swallowed (stale value stays) and logged via diag.

**`Web/WebServer.cs`**
- `WebOptions` (line 21) gains `PublicAddress? ServerAddress` (null in tests that don't wire it → old Host-header behavior, keeps existing tests green where not updated).
- **New endpoint** `GET /api/server/address` (admin auth like the rest) → `{ "host": "203.0.113.7", "source": "http" }` or `{ "host": null, "source": "none" }`.
- `POST /api/networks/{id}/clients` (lines 146-159): `ServerHost` **removed** from `ClientBody` (line 65); `serverHost` = `o.ServerAddress?.Current ?? ctx.Request.Host.Host`. The resolution stays in the web layer, so `IClientAdmin.CreateClient` / `ClientStore` signatures are unchanged.
- **SSE** (`/api/events`, line 227): bridge `PublicAddress.Changed` into the existing stream as an `address` event, so the UI updates the displayed IP live (the stream already bridges `PresenceChanged` the same way).

**`Web/static/app.js`** (add-device handler, lines 332-366)
- Delete the editable `host` input and the `body.serverHost` send (line 356).
- The modal shows a **read-only** line `server host (auto): 203.0.113.7` — value fetched from `GET /api/server/address` when the modal opens, plus on the `address` SSE event (refetch, same cache-invalidation convention as presence events).
- `source: "none"` / host null → yellow note: "server address not detected — the request host will be used; pin it with `--public-ip`".

**`Program.cs`** (lines 229-243)
- Parse `--public-ip` / `IDNET_PUBLIC_IP` (fail loud on `IPAddress.Parse`, same as `--web-host`).
- Construct the detector, hand `Observe` to `CoordinationServer`, start the refresh loop, pass it into `WebOptions`.
- Console: replace the banner line "(… the config's 'server host' defaults to the request's Host header — set it explicitly when using a tunnel)" with the resolved address + its source.

**Tests** — `tests/IdNet.Tests/`
- `PublicAddressTests.cs` (new): pin beats everything; http beats observed; observed only public (10.x / 172.16/12 / 192.168.x / loopback / link-local rejected, `::ffff:` mapped handling); URL chain fallback (first URL 500 → second wins); non-IPv4 response ignored; dedupe (no `Changed` storm); stale value survives a failed refresh. HTTP via a fake `HttpMessageHandler`.
- `WebApiTests.cs` (135-150): with a wired detector (fixed value, e.g. `203.0.113.7`), `POST …/clients` returns `"server": "203.0.113.7"` **regardless of the request Host header** and ignores a `serverHost` field if one is sent; new test for `GET /api/server/address`; unauthenticated → 401.

### 2. Core (`src/IdNet.Core`)

**`CoordinationServer.cs`** — optional ctor parameter `Action<IPEndPoint>? endpointObserved = null` (line 138), invoked in `UdpLoopAsync` for every received datagram (line ~453; cheap — dedupe lives in the detector). No other Core changes: `ClientStore.CreateClient` keeps taking `serverHost` (the web layer resolves it), `ClientConfig` unchanged.

### 3. Docs

- `knowledge-base/web-api-contract.md` (70-88): drop `serverHost` from the POST body; add `GET /api/server/address`; document the resolution order (pin → http → observed → request Host) and that the field is gone from the UI.
- `README.md` (74-80) + `knowledge-base/deploy-run.md` (48-54): "add device" no longer asks for the server host; new `--public-ip`/`IDNET_PUBLIC_IP` flag documented (recommended when auto-detection can't work: CGNAT, no egress).
- `plans/features/join-links.md` (line 29): the join link will use the same `ServerAddress.Current` resolution — noted there when that plan is implemented.
- `knowledge-base/containerization.md`: in Docker the observed source is the container IP (filtered as private) → the HTTP path is the one that works; pin as the alternative.

## Compatibility / migration

- **Breaking API change**: `serverHost` in the POST body is ignored/removed. Server and UI ship in one binary — no cross-version pairing to support (same convention join-links.md relies on).
- Config JSON format unchanged; existing profiles keep working.
- Servers behind CGNAT / without egress: auto-detection yields nothing → Host-header fallback (today's behavior) with a visible warning; `--public-ip` is the documented fix.
- IPv6-only WAN is not supported end-to-end anyway (clients resolve `server` to the first IPv4 — `NetConfig.ResolveEp`, NetConfig.cs:175); out of scope, noted in docs.
- The observed source's **port** is ignored — ports stay `tcpPort`/`udpPort` from the server config, as today.

## Phases (each independently verifiable; `dotnet build -c Release && dotnet test -c Release` after each)

1. **Detector**: `PublicAddress` + `PublicAddressTests`.
2. **Core hook**: `endpointObserved` on `CoordinationServer` (no behavior change, existing tests stay green).
3. **Server backend**: `WebOptions` field, `GET /api/server/address`, new resolution in POST, SSE bridge, `Program.cs` wiring + flag, banner; `WebApiTests` updates.
4. **UI**: read-only address line + warning + SSE live update; manual QA in the browser.
5. **Docs**: contract, README, deploy-run, containerization; full build + test run.

## Open questions (decisions made for this plan — adjust before implementing)

1. **Priority pin > http > observed** (not observed > http): the HTTP-echoed IP is the authoritative WAN address and keeps working in Docker; the observed source is a bonus for no-egress setups. A pin always wins.
2. **`serverHost` removed from the API entirely** rather than "kept but ignored": the API should not offer what the UI forbids; programmatic adders get the same auto-resolution (or pin the address with `--public-ip`).
3. **Refresh interval 10 min**, probe timeout ~5 s per URL, two URLs in the chain — all injectable for tests.
4. **Warning, not failure**: when nothing is detected, creation still succeeds with the request-Host fallback (today's behavior) so the admin UI never dead-ends; the warning + banner make the stale value visible.
