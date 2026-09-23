# Server-Controlled DNS — clients stop owning DNS config; DoH moves to the server

## Status: Completed (2026-09-23 — commit 1801df0)

Today every client profile carries its own resolvers (`ClientConfig.Dns`, desktop/Android profile `Dns` lists) and its own DoH toggle (`doh.enabled/url/route` on desktop + Android) — manual per-device config that the user must set up by hand, and that breaks in environments where the local DNS is provider-restricted. Instead the **server becomes the single DNS authority for the mesh**: the VPS's built-in DNS (already part of `--exit-node` setups) answers `*.idnet` from its directory and forwards foreign names to a **DNS-over-HTTPS provider configured in the server web UI**. Clients simply point their DNS at the mesh (the gateway's overlay IP), delivered by the server at registration — **no settings, no choice, no client-side DoH**.

## Target flows

**Admin (server web UI)**
1. New "DNS" section: enable/disable, listen port (default 53), DoH provider preset (Cloudflare / Google / AdGuard) or a custom DoH URL, optional plain-UDP upstream fallback, and a live status block (the served endpoint, query stats, last DoH error, warnings).
2. Changes apply at runtime: the DNS listener starts / stops / rebinds, and the updated endpoint is pushed to all connected members of the served network.

**Desktop (Linux)**
1. Connect → the server delivers the DNS endpoint (gateway overlay IP + port) inside `Registered`.
2. The app installs a named `IDNETDNS` nat chain redirecting the machine's udp/tcp 53 to the local resolver (`127.0.0.1:5353`); the local resolver forwards foreign names to the delivered endpoint (over the mesh) and keeps answering `*.idnet` from the live directory.
3. Disconnect / `cleanup-routing` → the chain is removed. The user never touches resolv.conf.

**Android**
1. Connect → `builder.AddDnsServer(<gateway overlay IP>)` (read from `Registered` before `Establish()`). The phone's DNS queries ride the existing `100.64.0.0/16` VPN route to the VPS's DNS. No `TunDnsResponder`, no local DoH, no provider pre-resolution.

## Design decisions

1. **The server is the single source of truth** for the DNS endpoint and upstream policy. Client profiles, `ClientConfig`, and the add-device form carry no DNS fields anymore.
2. **DoH runs on the server, not the client.** The VPS resolves the provider hostname and queries it with its own clean egress. This eliminates the client-side bootstrap problem (resolving the provider name before the tunnel is up), the whole `doh.route` direct/tunnel choice, and the Android "provider unreachable" failure class. `DohClient` is reused as-is as the server's upstream — `DnsServer.ForwardMode.Doh` already exists and needs no core changes beyond stats.
3. **Delivery**:
   - `Registered` gains an optional `Dns` field (`DnsEndpoint { Ip, Port }`, omitted when null) — no race: Android reads it before `Establish()`.
   - A new control message `DnsPolicy { DnsEndpoint? Dns }` covers runtime changes: web-UI save, DNS on/off, gateway overlay-IP change (re-registration). Pushed to every member of the served network.
   - `MeshNode` stores the latest policy, exposes it, and raises `DnsPolicyChanged`.
   - New client + old server: no field / message → the client simply has no idnet DNS (documented; a server upgrade is required). Old client + new server: the extra JSON field is ignored and `DnsPolicy` arrives as `ControlUnknown` — both already-tolerated conventions, no breakage.
4. **The endpoint is the built-in gateway's overlay IP** (mesh-routable). The built-in gateway joins the default network only, so the policy is served to default-network members only for now; other networks receive null (follow-up: gateway joins more networks). No `--exit-node` ⇒ no endpoint ⇒ the web UI shows a warning and the policy stays off.
5. **The web UI is the sole source of truth** for DNS settings, persisted as `dns.json` in the data dir via a new `DnsStore` (NetworkStore conventions: atomic write, lock). The `serve` flags `--dns / --dns-port / --dns-upstream / --dns-forward` are removed; when enabled the listener binds `0.0.0.0:port` (root, as today). README + docker-compose updated.
6. **Desktop system DNS via iptables NAT REDIRECT**, not resolv.conf surgery — robust against NetworkManager / systemd-resolved churn. The local resolver (`127.0.0.1:5353`) is kept as a **config-free forwarder**: foreign names → the delivered endpoint, `*.idnet` → live directory (existing behavior, still works while the VPS DNS is down). The upstream socket is unmarked — the overlay endpoint routes via the TUN in full-tunnel (table 200) and via the main table in split, so no `SO_MARK` is needed.
7. **Android**: `AddDnsServer` with the overlay IP (already covered by the existing `100.64.0.0/16` VPN route); if a future endpoint is non-overlay (public-IP fallback), reuse the existing `/32` route pattern. `SetBlocking(true)` in full-tunnel is unchanged.
8. **Proxy mode (desktop)**: the Socks5 tunnel resolvers become the server-delivered endpoint (replacing the profile's `Dns` list); the local-fallback behavior is unchanged.
9. **Mac is out of scope**: it keeps `Profile.Dns` and ignores the new field/message (old behavior).
10. **`ClientConfig.Dns` is removed**; the "Add device" modal's "dns (optional)" input goes away. Config JSON stays compatible in both directions (unknown fields are ignored, per the existing `ClientConfig.Parse` contract).

## Changes by component

### 1. Core (`src/IdNet.Core`)

**`Control.cs`** — add:

```csharp
public sealed record DnsEndpoint(string Ip, int Port);

// Registered: optional field, JsonIgnore(WhenWritingNull), same pattern as Subnet / LatestUpdate
public DnsEndpoint? Dns { get; init; }

public sealed record DnsPolicy : ControlMessage
{
    public DnsEndpoint? Dns { get; init; } // null = DNS off / not served in this network
}
```

**`MeshNode.cs`** — seed the policy from `Registered.Dns` (line ~256) and apply `DnsPolicy` in the `OnControl` switch; expose:

```csharp
public DnsEndpoint? Dns { get; private set; }
public event Action<DnsEndpoint?>? DnsPolicyChanged;
```

**`ClientConfig.cs`** — remove the `Dns` property.

**`ClientStore.cs`** — `CreateClient` loses its `dns` parameter and the `Dns` assignment.

**`DnsServer.cs`** — no forwarding changes (Doh mode already works); add small counters for the admin status block: `public (long Queries, long AnsweredLocal, long Forwarded, long Failed) Counters` (Interlocked longs, read via a property).

**`TunDnsResponder.cs`** — **removed** (Android was its only consumer), plus `tests/IdNet.Core.Tests/TunDnsResponderTests.cs`.

### 2. Server (`src/IdNet.Server`)

**`DnsStore.cs` (new)** — `dns.json` in the data dir, NetworkStore conventions (lock, atomic temp+rename write, load-once):

```csharp
public sealed record DnsSettings(bool Enabled, int Port, bool UseDoh, string DohUrl, string? PlainUpstream);
// defaults: Enabled=true, Port=53, UseDoh=true, DohUrl=https://cloudflare-dns.com/dns-query, PlainUpstream=null
public sealed class DnsStore { public DnsSettings Current { get; } public void Save(DnsSettings s); }
```

**`Program.cs`**
- Remove the `--dns / --dns-port / --dns-upstream / --dns-forward` flags and the boot-time `DnsServer` block.
- New runtime DNS controller (a small local class is fine): builds/tears down `DnsServer` (+ its `DohClient` when `UseDoh`) from `DnsStore.Current`, so the web UI can toggle/rebind at runtime. Forwarding: `UseDoh` → `ForwardMode.Doh` with a server-side `DohClient` (plain egress, no socket mark) + optional plain-UDP upstream as fallback; else `ForwardMode.Direct` to `PlainUpstream` (or REFUSED when empty — the existing behavior).
- Endpoint resolver: `DnsEndpoint? EndpointFor(string networkId)` = `settings.Enabled && gateway registered` ? `(gwNode.OverlayIp, settings.Port)` : null (default network only for now).
- `CoordinationServer`: new optional ctor param `Func<string, DnsEndpoint?>? dnsEndpoint` used in `OnRegister` to fill `Registered.Dns`; new public `void SendToNetwork(string networkId, ControlMessage msg, string? except = null)` wrapping the existing private `Broadcast`/`SafeSend`.
- Push `DnsPolicy` on: web-UI save (to the served network), and on gateway re-registration (the `PresenceChanged` joined event for node "exit-node" — the overlay IP may have changed).

**`Web/WebServer.cs`**
- `GET /api/dns` → `{ settings, endpoint: {ip,port} | null, warnings: [...], counters, doh: {errorCount, lastErrorAt, lastMessage} }`.
- `PUT /api/dns` → validate (port 1–65535, DoH URL is https, plain upstream is an IPv4), persist via `DnsStore`, apply at runtime (start/stop/rebind the listener), push `DnsPolicy`. Bind failure (e.g. port in use / not root) → `409` with the reason, settings stay persisted.
- `POST …/clients` body no longer reads `dns` (old UIs sending it are simply ignored).

**`Web/static/index.html` + `app.js`**
- New "DNS" card (server-global, outside the network list): enable checkbox, port input, provider preset `<select>` (Cloudflare / Google / AdGuard → fills the endpoint input) + custom endpoint input, plain-UDP upstream input (optional), save button, status block (endpoint, counters, DoH last error, warnings like "DNS is enabled but no exit node is running — the endpoint is not served").
- "Add device" modal: remove the `dns (optional)` input and `body.dns` handling.

### 3. Desktop (`src/IdNet.Desktop`)

**`Profile.cs` / `ProfileStore.cs`** — remove `Dns`, `DohUrl`, `DohRoute`, `DohEnabled`; `FromClientConfig` no longer reads `cfg.Dns`.

**`Program.cs`** — remove `--dns-doh-url` / `--dns-doh-route` parsing, `IDNET_DNS_DOH_URL` / `IDNET_DNS_DOH_ROUTE` env, and the `app.DohUrlOverride` / `DohRouteOverride` plumbing.

**`Engine.cs`**
- Remove the client-side `DohClient` creation, `DohStats` / `DohError` / `GetDnsStats`, and the `SessionParams` DoH fields.
- `StartLocalDns`: the resolver's foreign-name upstream = the current `MeshNode.Dns` endpoint (single upstream, `ForwardMode.Direct`); policy null/absent → zone-only answering (foreign names REFUSED, the existing no-upstream behavior).
- `DnsPolicyChanged` handler: hot-swap the local resolver's upstream (dispose + rebuild `DnsServer` — it is cheap; directory reference is unchanged).
- On connect (policy enabled) install the `IDNETDNS` nat chain; on disconnect / policy-off remove it. `cleanup-routing` also removes it (crash recovery).
- Proxy mode: `Socks5Proxy` tunnel resolvers = the policy endpoint (replacing `p.Dns`); local fallback unchanged.

**`NetConfig.cs` (or a small new `DnsRedirect.cs`)** — pure, testable command builders (same convention as the existing iptables command lists):

```
iptables -t nat -N IDNETDNS                (idempotent: -C first)
iptables -t nat -A IDNETDNS -p udp  --dport 53 -j REDIRECT --to-ports 5353
iptables -t nat -A IDNETDNS -p tcp  --dport 53 -j REDIRECT --to-ports 5353
iptables -t nat -A OUTPUT  -p udp  --dport 53 -j IDNETDNS
iptables -t nat -A OUTPUT  -p tcp  --dport 53 -j IDNETDNS
# teardown: flush + delete OUTPUT jumps, delete chain
```

**`Web/ClientWebServer.cs`** — remove `Dns` / `DohUrl` / `DohRoute` / `DohEnabled` from the profile create/update APIs, remove `GET /api/dns/stats`, remove the `doh-error` SSE frame + subscription.

**`Web/static/index.html` + `app.js`** — remove the DNS section (upstreams input, DoH toggle, provider select, endpoint, route), the `dns`/`doh` profile badges, and the `renderDoh` / SSE wiring.

### 4. Android (`src/IdNet.Droid`)

**`ProfileStore.cs` (Profile record)** — remove `Dns`, `DohEnabled`, `DohUrl`, `DohRoute`.

**`ProfileEditActivity.java`** — remove the DNS/DoH UI block (resolvers field, DoH checkbox, provider preset spinner, endpoint field, route spinner) and its load/save logic.

**`MainActivity.java`** — remove the DoH re-validation and the `ConnectionConfig` `doh` / `dns` wiring.

**`ConnectionConfig.java`** — remove the `Doh` and `DnsServers` fields.

**`IdNetVpnService.java`**
- Remove the DoH setup, the provider pre-resolution (`resolveProviderIp`), and the `TunDnsResponder` wiring.
- After `StartAsync` (registration done, before `Establish`): read `node.Dns` (from `Registered`); when present → `builder.AddDnsServer(ip)` (overlay IP — covered by the existing `100.64.0.0/16` route; non-overlay → the existing `AddRoute(ip, 32)` pattern). Absent → no `AddDnsServer` at all (the phone keeps its normal DNS, same as today with an empty profile).
- Hot `DnsPolicyChanged` while connected: log only (reconnecting picks it up — an Android VPN DNS change requires re-establishment; noted in the code, not a user-facing flow).

## Compatibility & migration

- Old `profiles.json` with `dns` / `doh*` fields → System.Text.Json ignores unknown properties → they are silently dropped on the next save. No migration code.
- Old client + new server → old behavior (field ignored, `DnsPolicy` = `ControlUnknown`).
- New client + old server → no idnet DNS (a server upgrade is required; one line in the release notes).
- Join links / config JSON keep working (`dns` simply stops being emitted and read).
- Existing server deployments: the `--dns*` flags disappear; the web UI "DNS" card (persisted `dns.json`, sane defaults) takes over. README + docker-compose updated in the same change.

## Tests

- **Core**: `DnsPolicy` framing round-trip; old/new tolerance (unknown type both ways); `MeshNode` policy application (Registered seed + `DnsPolicy` update + event); `DnsServer` in `ForwardMode.Doh` with an injected `DohClient` (foreign name goes over DoH, zone stays local, plain-UDP fallback on DoH failure); the new `Counters`.
- **Server**: `DnsStore` persistence (load/save/atomicity, defaults); WebServer `GET/PUT /api/dns` (validation, 400s, runtime apply, bind-failure 409); `Registered.Dns` seeding + `DnsPolicy` push on change via the existing `CoordinationServer` test harness.
- **Desktop**: the `IDNETDNS` command builder (exact iptables lines, idempotent add, teardown, included in `cleanup-routing`); Engine: resolver upstream from the policy + hot-swap on `DnsPolicyChanged` (existing test seams).
- **Android**: compile + manual device test — connect against a DNS-enabled server, a public name and a `*.idnet` name both resolve through the mesh, no DNS UI left in the profile editor (same bar as the previous Droid DNS work).
- `dotnet build -c Release` + the full test suite green.

## Phases

1. **Core protocol** — `DnsEndpoint`, `Registered.Dns`, `DnsPolicy`, `MeshNode` exposure + tests.
2. **Server** — `DnsStore`, runtime listener controller, server-side DoH upstream, `/api/dns` + admin UI card, `DnsPolicy` pushes, `ClientStore`/add-device `dns` removal.
3. **Desktop** — config removal (profile, CLI/env, UI/API), local resolver rewired to the delivered endpoint, `IDNETDNS` automation + cleanup, proxy-mode wiring.
4. **Android** — config removal, `AddDnsServer` from the policy, `TunDnsResponder` removal.
5. **Docs & verification** — README (DNS section, full-tunnel caveat), knowledge-base (`architecture.md`, `server.md`, `desktop-client.md`, `android-client.md`, `web-api-contract.md`), full suite, manual Android device test.

## Follow-ups (out of scope)

- DNS for named networks (built-in gateway joins them; endpoint per network).
- Public-IP endpoint fallback (DNS without an exit node; needs the server to know its own public address).
- Automatic system DNS on the Mac client (it receives the policy but ignores it for now).
