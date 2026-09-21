# DNS-over-HTTPS in IdNet.Desktop

## Status: Completed (2026-09-21 — commit 5245094)

Replace plain-UDP upstream forwarding in the Desktop client with DNS-over-HTTPS (DoH), with a toggle to route DoH traffic directly through the local internet connection or through the idnet tunnel, and expose error-only statistics.

**Scope**: `src/IdNet.Desktop` only. Server-side DNS is out of scope.

## 1. DoH Client (`src/IdNet.Core/DohClient.cs`)

New class `DohClient` responsible for resolving DNS queries over HTTPS:

- `HttpClient` with `SocketsHttpHandler` for connection pooling and keep-alive
- POST requests with `Content-Type: application/dns-message`, body is binary DNS wire format (reuse existing `DnsWire.BuildQuery` / `DnsWire.ParseResponse` from `DnsServer.cs:27,121`)
- Configuration: provider URL, timeout, retry count
- `SO_MARK` support via custom `Socket` in `SocketsHttpHandler.ConnectCallback` for direct-route mode (same pattern as `DnsServer.cs:287-293`)

Surface:

```csharp
sealed class DohClient : IDisposable
{
    DohClient(string url, TimeSpan timeout, int retries, bool useSocketMark);
    Task<byte[]?> ResolveAsync(byte[] query, CancellationToken ct);
    void UpdateUrl(string url);
    void UpdateRoute(DohRoute route);
}
```

## 2. Route Switching (Direct vs Tunnel)

New enum and config field:

```csharp
enum DohRoute { Direct, Tunnel }
```

- **Direct**: `SocketsHttpHandler` opens sockets with `SO_MARK = 0x4944` so traffic bypasses the TUN and goes straight through the local internet connection. This is critical when the full tunnel is active — without it, DoH queries would loop back into the tunnel.
- **Tunnel**: DoH HTTP request is wrapped via the existing mesh tunnel mechanism (`MeshNode.ForwardDnsViaTunnelAsync` or a new TCP-tunnel analogue). Traffic exits through the idnet exit node, providing DNS privacy at the cost of latency.
- Hot-reload: switching route updates `DohClient` without restart, via REST API or profile change.

## 3. Integration into DnsServer Forwarding

Extend `ForwardMode` enum (`DnsServer.cs:246`):

```csharp
enum ForwardMode { Direct, Tunnel, Doh }
```

In `DnsServer.ForwardQueryAsync()` add a `Doh` branch that calls `DohClient.ResolveAsync()`. Fallback chain: DoH → Direct UDP → SERVFAIL.

Desktop wires this up in its startup/configuration flow, passing the selected `DohRoute` and provider URL.

## 4. Configuration

Desktop-specific configuration (stored in profile or `~/.config/idnet/`):

- `doh.url` — DoH provider endpoint (e.g. `https://cloudflare-dns.com/dns-query`)
- `doh.route` — `direct` | `tunnel`
- `doh.enabled` — boolean toggle; when false, falls back to existing UDP forwarding

CLI/env overrides for the Desktop process:

- `--dns-doh-url URL` / `IDNET_DNS_DOH_URL`
- `--dns-doh-route direct|tunnel` / `IDNET_DNS_DOH_ROUTE`

Web UI: dropdown for provider URL (with custom input), toggle for route, enable/disable switch.

## 5. Error Statistics (`DohStats`)

Minimal error-only tracking:

```csharp
record DohStats(
    DateTime? LastErrorAtUtc,
    long ErrorCount,
    string? LastErrorMessage
);
```

- Updated on every DoH failure: HTTP error, timeout, parse failure, connection refused
- No success metrics — only errors and their timestamps
- Exposed via:
  - `GET /api/dns/stats` in `ClientWebServer.cs`
  - SSE event `doh-error` pushed on each failure
  - Web UI: small status indicator showing last error time + count

## 6. Implementation Order

1. `DohClient` + unit tests (wire format round-trip, mock HTTP handler)
2. Integrate into `DnsServer.ForwardQueryAsync()` as `ForwardMode.Doh`
3. `SO_MARK` support for Direct route
4. Tunnel route via mesh
5. Desktop configuration wiring (profile store, CLI flags, env vars)
6. `DohStats` + REST/SSE endpoints in `ClientWebServer.cs`
7. Web UI controls (provider selector, route toggle, error display)
8. Integration tests
