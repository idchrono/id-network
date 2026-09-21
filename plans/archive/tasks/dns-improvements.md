# DNS Improvements

## Status: Completed (2026-09-21 — commit c2e472d, all 7 items)

## Context

After implementing CNAME support, parallel failover, and stealth-mode local-fallback suppression, several DNS quality improvements remain. These are lower priority but would improve robustness, correctness, and observability.

## Items

### 1. Respect TTL from DNS responses instead of hardcoded 10s cache TTL

`Socks5Proxy` caches all answers for a fixed `DnsCacheTtl = 10s`. The DNS response already carries a per-record TTL that should be used (clamped to a min/max range, e.g. 5s–300s) so popular domains aren't re-resolved every 10s and short-lived records don't outlive their validity.

**Files:** `src/IdNet.Desktop/Socks5Proxy.cs` (`ResolveTargetAsync`, `_dnsCache`)

### 2. Negative caching for NXDOMAIN / SERVFAIL

Failed lookups are not cached at all — repeated queries for nonexistent domains hit the tunnel resolvers every time. Cache negative results with a short TTL (~30s) to avoid redundant network traffic.

**Files:** `src/IdNet.Desktop/Socks5Proxy.cs` (`ResolveTargetAsync`, `_dnsCache`)

### 3. EDNS(0) support

No EDNS OPT record is sent in queries. Some resolvers truncate responses >512 bytes without EDNS, causing resolution failures for domains with many records. Add an OPT record advertising a 4096-byte buffer.

**Files:** `src/IdNet.Core/DnsServer.cs` (`DnsWire.BuildQuery`)

### 4. O(n) cache cleanup on every write

`ResolveTargetAsync` iterates the entire `_dnsCache` dictionary on every cache write to evict expired entries. Switch to lazy eviction (check-on-read) or a periodic background sweep.

**Files:** `src/IdNet.Desktop/Socks5Proxy.cs` (`ResolveTargetAsync`)

### 5. DNS metrics / diagnostics counters

No visibility into DNS behaviour: cache hit/miss ratio, tunnel vs local resolution counts, failure rates, average latency. Export counters (e.g. via the existing diag callback or a stats struct) so operators can diagnose DNS issues.

**Files:** `src/IdNet.Desktop/Socks5Proxy.cs`, `src/IdNet.Desktop/StatsStore.cs`

### 6. Configurable upstream forward timeout in DnsServer

`DnsServer.ForwardQueryAsync` hardcodes a 5-second timeout for direct-mode upstream queries. This should be configurable and ideally coordinated with the proxy-side `DnsTimeout`.

**Files:** `src/IdNet.Core/DnsServer.cs` (`ForwardQueryAsync`)

### 7. Retry with backoff for transient DNS errors

When an upstream returns SERVFAIL or a socket error occurs, the query fails immediately. Add bounded retry (e.g. 2 attempts, exponential backoff) for transient failures before giving up.

**Files:** `src/IdNet.Desktop/Socks5Proxy.cs` (`QueryOneResolverAsync`), `src/IdNet.Core/DnsServer.cs` (`ForwardQueryAsync`)
