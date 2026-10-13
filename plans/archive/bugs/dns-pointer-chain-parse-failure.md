---
type: bug
status: completed
created: 2026-10-13
updated: 2026-10-14
---

# DNS codec rejects responses with chained compression pointers (DoH "unparseable" → SERVFAIL)

## Status: Completed (2026-10-14 — 38562a3)

## Summary

`DnsWire.TryParseResponse` fails on perfectly legal upstream DNS responses whose record names use a chain of two or more message-compression pointers. The DoH path (`DohClient.SendOnceAsync`) then reports `unparseable DNS response from the DoH provider`, and with no plain-UDP fallback configured every affected lookup ends as SERVFAIL to applications — visible in the client status line as accumulating "N DoH error(s), last: unparseable DNS response from the DoH provider". Simple domains (single pointer or NXDOMAIN) parse fine, so breakage looks selective; telemetry-heavy names (`us.i.posthog.com`, `mtalk.google.com`) fail constantly.

## Context

Live incident on this machine 2026-10-13: client v2026.10.12 in TunnelDoh mode through gateway `secondary-node`; `/api/logs` shows a continuous stream of `doh: unparseable DNS response from the DoH provider` + `dns: <name> -> upstream failed, SERVFAIL`.

Root cause — `src/IdNet.Core/Dns/DnsServer.cs`, `DnsWire.TryReadName`:

- Line 273: `if (end >= 0 || at + 1 >= data.Length) return false;` rejects any second compression pointer encountered after the first one has been followed (`end >= 0`).
- RFC 1035 permits a pointed-to name region to itself contain pointers (pointer chains); Google's responses do this routinely. The hop guard `hops > 4` at lines 286–291 was clearly meant for loop protection but is unreachable dead code because of the line-273 rejection.
- Real captured response, A query for `us.i.posthog.com`: answer[1] NAME = `\xC0\x2E` → offset 46 contains labels ending in another pointer `\xC0\x19` → parse fails at that second pointer.

Reproduction (faithful port of the parser run against live dns.google, same day):

```
us.i.posthog.com    FAIL ancount=9 answer[1]: SECOND pointer after following one already
mtalk.google.com    FAIL ancount=2 ...   clients1.google.com  FAIL ...
www.google.com      OK                   example.com          OK
```

Re-capture command (store hex in fixtures, do not fetch live from tests):

```bash
python3 -c "import struct,http.client,ssl;enc=lambda n:b''.join(bytes([len(l)])+l.encode() for l in n.split('.'))+b'\x00';q=struct.pack('!HHHHHH',0x1234,0x0100,1,0,0,0)+enc('us.i.posthog.com')+struct.pack('!HH',1,1);c=http.client.HTTPSConnection('dns.google',context=ssl.create_default_context());c.request('POST','/dns-query',body=q,headers={'Content-Type':'application/dns-message','Accept':'application/dns-message'});print(c.getresponse().read().hex())"
```

Affected call sites (all share the core; fix benefits every platform — Linux/macOS clients and Android):

- `src/IdNet.Core/Dns/DohClient.cs:260` — parse gate in `SendOnceAsync`; failure produces the error stat + SSE `doh-error`.
- `src/IdNet.Core/Dns/DohClient.cs:186` — `ResolveAddressesAsync` (provider pin refresh) silently returns null on such responses.
- `src/IdNet.Core/Dns/DnsServer.cs:608, 691` — plain-upstream forward path and its SERVFAIL-retry check parse with the same codec.

## Scope

Included:

- Fix pointer-chain handling in `DnsWire.TryReadName`.
- Regression tests from captured real-world fixtures + synthetic chain/cycle cases.

Excluded:

- DoH transport, routing modes, gateway selection — all verified working during diagnosis.
- The related latent gap that `TryParseResponse` never reads NSCOUNT (authority section is skipped only by accident when ARCOUNT=0) — tracked as an open question below, not fixed here unless trivially adjacent.
- Status-line wording changes ("unparseable" stays a valid error for genuinely corrupt bodies).

## Acceptance Criteria

- [x] `TryParseResponse` returns true on captured dns.google responses for `us.i.posthog.com`, `mtalk.google.com`, `clients1.google.com`, with correct A records and questionName extracted.
- [x] Multi-pointer chains parse; a pointer cycle (or chain longer than the hop limit) still fails safely — no infinite loop, no exception.
- [x] `newOffset` semantics unchanged: points just past the first compression pointer pair of the name-as-written, so subsequent records scan correctly (single-pointer and uncompressed names behave exactly as before).
- [x] New unit tests in `tests/IdNet.Tests/DnsServerTests.cs`; full `dotnet test` suite passes.
- [ ] Live check on this machine: after deploying the rebuilt client, `dig @127.0.0.1 -p 15353 us.i.posthog.com A +short` answers with addresses (no SERVFAIL) and the DoH error counter in `/api/state`/status line stops growing.

## Approach

1. Per AGENTS.md: run `impact({target: "TryReadName", direction: "upstream"})` (and on `TryParseResponse`) before editing; report callers/risk.
2. In `src/IdNet.Core/Dns/DnsServer.cs`, `DnsWire.TryReadName`:

   ```csharp
   // before
   if ((len & 0xC0) == 0xC0)
   {
       if (end >= 0 || at + 1 >= data.Length) return false; // rejects any second pointer in the chain
       ...
       end = at + 2;

   // after
   if ((len & 0xC0) == 0xC0)
   {
       if (at + 1 >= data.Length) return false;             // truncated pointer pair only
       ...
       if (end < 0) end = at + 2;                           // scan resumes after the FIRST pointer pair, chain depth irrelevant
   ```

   The existing `hops > 4` guard now becomes reachable and is the loop protection. Bounds checks (`ptr >= data.Length`, label length/ASCII) stay as-is.
3. Update stale doc comments: class summary line "one-level pointer handling in answers" (DnsServer.cs ~line 11) → chains up to `MaxPointerHops`; keep a constant for the hop limit if convenient.
4. Tests in `tests/IdNet.Tests/DnsServerTests.cs` (`TryParseResponse_*` facts, following existing naming style):
   - Captured real-world fixtures as hex constants (us.i.posthog.com 9-answer response; mtalk.google.com) → parse succeeds, expected A/CNAME values extracted.
   - Synthetic: name with two chained pointers parses and `questionName`/scan offset are right; pointer cycle (`A→B→A`) returns false without hanging; existing single-pointer behavior covered by current suite stays green.
5. Full test run: `dotnet test`.
6. Deploy & verify live on this machine (the incident host): rebuild linux client, restart `idnet-client-linux.service`, then the dig check from acceptance criteria and watch `/api/logs` for absence of new `doh:` lines over a couple of minutes while telemetry apps query posthog/mtalk names.

## Alternatives Considered

- **Keep rejection; add plain UDP fallback on parse failure** — hides a wrong parser, leaks DNS outside the mesh in TunnelDoh mode (defeats the point of that mode), and every other caller (`ResolveAddressesAsync`, gateway DoH) stays broken.
- **Replace `DnsWire` with System.Net.Dns or a third-party codec** — kills the deliberate minimal-codec design, adds dependency weight for one guard bug; system DNS would also re-enter our own redirected resolver (the recursion-guard machinery exists precisely because we can't use it).
- **Special-case CNAME RDATA only / skip answer names without parsing** — still must scan owner names to locate records; correct chain handling is smaller and fixes all name fields uniformly.

## Risks & Open Questions

- Hop limit value: 4 kept as-is (chains of depth ≥2 are rare in the wild, cycles terminate there). Revisit only if field data shows deeper chains.
- Latent NSCOUNT gap in `TryParseResponse` (authority section not skipped explicitly): currently harmless for our NOERROR/NXDOMAIN handling but worth a follow-up bug plan; decide during implementation whether it is trivially adjacent enough to fold in.
- Fixtures are CDN-dependent snapshots — store hex, never fetch live from tests; re-capture command documented above if Google's output shape changes and new fixtures are wanted.

## Implementation Result

**Status:** completed (live check remains) · **Date:** 2026-10-14 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Allow hop-bounded pointer chains in DnsWire.TryReadName + regression tests | done | Chains accepted, `end` set only on first pointer pair, `MaxPointerHops = 4` guard now reachable; doc comments updated; 7 new `TryParseResponse_*` tests with captured fixtures + synthetic chain/cycle/over-limit cases. |

**Changed areas:** `src/IdNet.Core/Dns/DnsServer.cs` (DnsWire.TryReadName fix, MaxPointerHops constant, class/method summaries); `tests/IdNet.Tests/DnsServerTests.cs` (+7 tests).
**Verification:** impact pre-edit: HIGH risk / 9 impacted symbols (callers TryParseQuery/TryParseResponse → DohClient + client DNS flows; change behavior-preserving except chains now parse). Targeted run `dotnet test IdNet.slnx --filter "FullyQualifiedName~TryParseResponse"`: 7/7. Full suite: **942/942 passed** (baseline was 935); DnsServerTests re-run ×3 deterministically green; one transient unrelated failure on an intermediate full run, not reproduced in two subsequent clean runs.
**Manual checks remaining:** deploy & verify live — rebuild linux client, restart `idnet-client-linux.service`, then `dig @127.0.0.1 -p 15353 us.i.posthog.com A +short` answers (no SERVFAIL) and the DoH error counter stops growing while telemetry apps query posthog/mtalk names (~2 min watch of `/api/logs`).

**Deviations & notes:**
- The plan's embedded `us.i.posthog.com` fixture hex was internally inconsistent (header ANCOUNT=9 but transcription had dropped one A record). Fixed by re-capturing a faithful dns.google snapshot 2026-10-13/14 via the documented command: CNAME + 8 chained-owner A records, self-consistent with its header; tests assert its exact decoded values.
- `newOffset` is asserted through the public API (`TryParseResponse`) since `TryReadName` is private — record-alignment after every chained owner proves first-pair semantics (synthetic test decodes record 2 only if alignment holds).
- NSCOUNT/authority gap deliberately untouched (out of scope per plan) — remains a candidate follow-up bug.
