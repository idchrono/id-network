---
type: Component
title: System-DNS redirection on macOS (pf anchor)
description: The pf twin of the Linux IDNETDNS chain — one rdr rule (plus a leading no-rdr source-port escape for a mixed list) loaded into the runtime pf anchor com.apple/000.idnet-dns only after an ordered proof (pf enabled, the live main ruleset's com.apple anchor points, the anchor read-back, a loopback self-test), and degraded with the failing layer named when any proof is missing.
tags: [core, macos, dns, pf]
status: stable
generated: { by: agent/deepseek-flash, at: 2026-11-25T01:13:07+05:00 }
sources:
  - id: issue-312
    resource: https://github.com/idchrono/id-network/issues/312
    title: 'macOS: domain traffic rules are silently inert while route trace and the observation panel report ok — the ordered prove-or-degrade install (pf enabled, main-ruleset anchor points, anchor read-back), the loopback redirect self-test, and the inert-reason layer words'
  - id: issue-254
    resource: https://github.com/idchrono/id-network/issues/254
    title: 'macOS 26 leak guard: the guard, DNS redirect and exit NAT load runtime pf anchors instead of rewriting/reloading /etc/pf.conf'
  - id: plan-135-dns-forwarding
    resource: https://github.com/idchrono/id-network/issues/135
    title: 'DNS forwarding: mixed DoH + plain DNS forwarder list with a one-time rename migration'
  - id: issue-295
    resource: https://github.com/idchrono/id-network/issues/295
    title: 'macOS dns-forwarding: the plain-escape rdr is a Darwin pf syntax error — the escape became a no rdr rule ahead of the rdr'
  - id: impl
    resource: src/IdNet.Core/Net/PfDnsRedirect.cs
    title: The rdr/escape rule builders (RuleLine, EscapeLine, Block), PfDnsRedirect.Plan (anchor, rules, kernel signatures), the ordered prove-or-degrade Install/InstallWith (pf status, main-ruleset anchor points, MissingAppleAnchorPoints, anchor read-back), install/remove, EnsurePfEnabled (pfctl -s info probe)
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: Engine.ProveLoopbackRedirect — the fourth proof layer (a fresh idnet-probe-<16 hex>.invalid query from an ephemeral source port to 127.0.0.53:53 must be counted by the session resolver within 1 s), DnsRedirectProven / DnsRedirectFailure, observationActive
  - id: anchor
    resource: src/IdNet.Core/Net/PfAnchor.cs
    title: The shared runtime anchor — names under com.apple/*, 0600 rule file, pfctl -a … -f load, -s rules/-s nat read-back and verify, -F all flush
---

# Purpose

Make a macOS machine use the local resolver (`127.0.0.1:<port>`) for DNS without resolv.conf surgery — mDNSResponder regenerates that file on network churn, so the rule lives in pf (which survives it). Since issue #254 the rule is loaded into the runtime anchor `com.apple/000.idnet-dns` and verified present in the kernel; the host's `/etc/pf.conf` is never written or reloaded. Installed ONLY for a session in the `dns-forwarding` [client DNS mode](client-dns-modes.md); removed on disconnect and by crash recovery (`cleanup-routing`). With a DoH-only forwarder list the resolver forwards nothing to :53 (DoH is 443),
so no sender exclusion is needed and the block is the plain one-rule rdr. A list with a PLAIN entry may dial a loopback
:53 (a resolver on this machine): the block then gains a leading `no rdr on lo0 inet proto { udp, tcp } from any port
53500:53515 to 127.0.0.0/8 port 53` escape ahead of that rdr — our plain transports bind their source port inside that
fixed range (`PlainDnsClient`, width 16), translation rules are first-match-wins, so those queries leave the box
untranslated instead of re-entering the redirection, while every ordinary client lookup (ephemeral source port) is still
captured. The escape is its own rule because Darwin's pf has no `!` port negation: a negated source-port range in the
`rdr` (the pre-#295 form) is a `syntax error` that makes pfctl refuse the whole anchor file and degrades the session
to system DNS. Engine calls `SetupDnsRedirectWithPlainEscape` exactly when a plain entry is live
(`PfDnsRedirectTests` pins both block shapes). The macOS counterpart of [dns-redirect](dns-redirect.md).

Since [#312](https://github.com/idchrono/id-network/issues/312) the redirect is **prove-or-degrade**: a rule the kernel merely stored was inert on the reporting host while every diagnostic said it worked, so the install now proves the whole pf path in order and refuses to call an unproven rule installed. The session degrades exactly like a failed install — `system` DNS, `observationActive: false`, one `routing rules inert` line quoting the layer that failed.

# Design

`Install(localPort, excludePlainSourcePorts)` runs `InstallWith` over the same `pfctl` seams `PfAnchor.Apply` takes, in a fixed order, and stops at the first unproven layer:

1. **pf enabled.** `EnsurePfEnabled` reads `pfctl -s info` and issues `pfctl -E` only when the status is not `Enabled`; the proof then re-reads `-s info` and requires `Status: Enabled`. `-E` may "succeed" while pf still reports itself off, and a translation rule on an off pf is inert. Failure: `pf disabled: …` (quoting the first status line it saw, then the not-enabled verdict), and `could not enable pf: …` when the probe or `-E` itself throws.
2. **Live main ruleset attaches the anchor points.** `pfctl -s rules` must carry **both** stock wildcards `rdr-anchor "com.apple/*"` and `anchor "com.apple/*"` (`MissingAppleAnchorPoints`, leading indentation and pfctl's trailing `all` tolerated). Our anchor is a child of those points: a replaced or partially loaded main ruleset never evaluates it, whatever the kernel stored. Failure: `main ruleset has no com.apple anchor point — … does not attach <points>; … is inert`.
3. **Anchor read-back.** `Plan` → `(com.apple/000.idnet-dns, Block(...), signatures)` through `PfAnchor.Apply`: the block goes verbatim into a unique 0600 rule file in the client config directory (created 0700 — `$XDG_CONFIG_HOME/idnet`, else `~/.config/idnet`), `pfctl -a com.apple/000.idnet-dns -f <file>` loads it, and the kernel is read back with `-s rules` and `-s nat` — `pfctl -sn` prints the `no rdr` escape and the `rdr` — and every signature must be present: `-> 127.0.0.1 port <localPort>`, `127.0.0.0/8`, and — when the plain escape is configured — the single tokens `no rdr on lo0` and `53500` (a whole range is not stable: pf builds print it `53500:53515` or `53500 >< 53515`). A missing signature flushes the anchor best-effort and throws the #254 wording. The temp file is removed in `finally`; the host's `/etc/pf.conf` is never written or reloaded. The anchor is named `000.idnet-dns` so it sorts before Apple's `0xx`/`2xx` children; a reconnect converges on one rdr rule because the anchor load replaces its previous content atomically.
4. **Loopback self-test** (in the Engine, not in `PfDnsRedirect` — it needs the live resolver). See below.

Nothing is loaded when layers 1–2 fail: an unproven host can no longer end up with an anchor that looks installed. `InstallWith` takes the runner and capture delegates (the `PfAnchor.Apply` seams), so the whole order — and each failing layer — is pinned off-macOS without root.

The block (the marker lines are comments for a human / for the pre-#254 file version; pf drops them from the kernel):

```
# idnet dns redirect begin — managed by the idnet client; do not edit between markers
# (the next line appears only when the forwarder list carries a plain entry)
no rdr on lo0 inet proto { udp, tcp } from any port 53500:53515 to 127.0.0.0/8 port 53
rdr pass on lo0 inet proto { udp, tcp } to 127.0.0.0/8 port 53 -> 127.0.0.1 port <localPort>
# idnet dns redirect end
```

The `no rdr` line exists only when the list carries a plain entry; a DoH-only session's block is exactly the two marker
lines around the single `rdr`. Translation rules are evaluated in order and the first match wins, so a query from the
plain forwarder's fixed source range is escaped before the `rdr` can capture it.

The `rdr` does the whole job — for a DoH-only list, loop avoidance needs no clause at all:

- `to 127.0.0.0/8` captures exactly apps → stub resolver (macOS always fronts DNS with mDNSResponder at 127.0.0.53; those packets leave via lo0 in both full-tunnel and split mode, since the loopback /8 route beats the tunnel's /1 defaults).
- The resolver never sends udp/53 from this machine (its only egress is DoH on 443), so nothing of ours can match the rule and loop back into us — the old `from not 127.0.0.2` sender exclusion (and the dedicated `DnsServer.UpstreamSource` it served) is gone.
- A MIXED list is the one exception: a plain forwarder can dial a loopback :53 itself, so the block gains the `no rdr` escape above (`EscapeLine`, #295) — never a negated `rdr`, which Darwin's pf rejects outright.

# The loopback self-test (prove the translation, not the rule)

Layers 1–3 prove the kernel stored a rule in an attached anchor; they cannot prove that a lookup is actually **translated** — the reporting host passed all of them while nothing reached the resolver. The fourth proof is behavioural, in `Engine.ProveLoopbackRedirect` (spec #312, Approach §1.4):

- one UDP A-query for a fresh `idnet-probe-<16 hex>.invalid` name leaves an **ephemeral** source port (a sticky port can be answered from a cache) for `127.0.0.53:53` — the OS stub macOS points ordinary app lookups at;
- the session resolver must **count** the query (`DnsServer.Counters.Queries`) within ~1 s. A counter, not a successful forward: NXDOMAIN, a forwarded answer and a silent stub that still reached us all count;
- a miss throws `loopback redirect inert (self-test not seen) — a fresh query to 127.0.0.53:53 did not reach the session resolver (…)`, which the install treats like any other failed layer: retry (bounded, 3 attempts), then degrade.

`Session.DnsRedirectProven` records the verdict separately from `DnsRedirectInstalled` ("the kernel stored the rule" is exactly the claim that was false). Platforms that prove another way — the Linux nat chain, the Windows adapter lists, Android's in-tunnel responder (no redirect to install) — mark it proven at install and skip the self-test; `Engine.LoopbackProbeSender` is the test seam that scripts either a delivered or a swallowed probe, so no unit test dials the host's stub.

# The deliberately deferred SystemConfiguration fallback

If the self-test passes but a real OS lookup still never reaches the resolver, a loopback `rdr` cannot capture this OS build's mDNSResponder traffic, and the fallback is the Windows-style shape (spec #312, Approach §2): bind the session resolver on `127.0.0.1:53`, point the active service's DNS servers at it through SystemConfiguration (`SCDynamicStore`, P/Invoked like `MacNetworkMonitor`), snapshot/restore the previous servers like `WinDnsOverride`, re-apply from the network-change callback, and keep the pf anchor for apps that dial loopback `:53` directly. That is **not implemented**: it is chosen by real-host evidence, and no `/etc/resolver` file is ever written (they are suffix-scoped only). The limitation it addresses is recorded in [client DNS modes](client-dns-modes.md) and [macOS client](../../clients/macos-client.md).

# Removal and pf state

`Remove()` never throws: it flushes `com.apple/000.idnet-dns` (`pfctl -a com.apple/000.idnet-dns -F all`) so a crashed session's redirect does not outlive the cleanup, then strips only this client's **pre-#254** marker block out of `/etc/pf.conf` (every other rule byte-for-byte) and reloads that file only when the strip actually changed it — never a whole-file rewrite on the install path. If macOS 26 refuses the reload (`Use of -f option …`), the strip is still on disk while the old kernel block survives until reboot; the anchor flush needs no reload and is unaffected. An emptied file is left in place: an inert pf.conf passes all traffic, so there is nothing to roll back.

Enabling pf happens on install by reading `pfctl -s info` and issuing `pfctl -E` only when the status is not `Enabled` — the old `sysctl net.inet.ip.fw.enable` probe is gone (modern macOS has no ipfw and answered "unknown oid", which produced a wrong enable decision). The install then re-reads the status and refuses to proceed unless pf reports `Status: Enabled` (#312). pf stays enabled after removal (harmless with no rules). Side effect worth knowing: if the host's main ruleset was already loaded but pf was disabled, `-E` re-activates those rules too — same blast-radius class as Linux installing iptables rules into a running kernel.

The rule/block builders and the `Plan` signatures are pure data asserted in `tests/IdNet.Tests/PfDnsRedirectTests.cs` (including the plain-escape shape, the `pfctl -s info` / `pfctl -E` split, `MissingAppleAnchorPoints`, and — over the `InstallWith` runner/capture seams — the ordered proof: the healthy call sequence, one test per failing layer with nothing loaded, and the #254 read-back failure still flushing the anchor). The Engine's self-test is covered by `ClientDnsModesTests` (a swallowed probe degrades with the layer word on the frame and one `routing rules inert` line; a delivered probe keeps observation active) and the anchor load/verify/flush contract is `PfAnchorTests`. Execution needs root (the client already is), shells out to `pfctl` via `MacNetConfig.RunIpc`/`CaptureIpc`, and a live macOS 26 run is the remaining manual check — a HIGH-base platform-integration surface, and #312's AC6 (a fresh name through the stub appears in `dns.recent`) is the deployment-time verification.
