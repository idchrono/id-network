---
type: Component
title: macOS exit-node NAT (pf anchor)
description: 'macOS exit-node role: one NAT rule plus one stateful pass loaded into the runtime pf anchor com.apple/000.idnet-nat, plus ip forwarding (the pf twin of Linux MASQUERADE).'
tags: [core, net, nat, macos]
status: stable
generated: { by: agent/deepseek-flash, at: 2026-11-25T02:24:00+05:00 }
sources:
  - id: issue-322
    resource: https://github.com/idchrono/id-network/issues/322
    title: 'macOS: serve the session resolver on loopback:53 and point the system DNS at it so domain rows see real traffic — the DNS redirection leaves pf, so the NAT anchor no longer shares the role with a DNS anchor'
  - id: issue-254
    resource: https://github.com/idchrono/id-network/issues/254
    title: 'macOS 26 leak guard: the guard, DNS redirect and exit NAT load runtime pf anchors instead of rewriting/reloading /etc/pf.conf'
  - id: component
    resource: src/IdNet.Core/Net/PfNat.cs
    title: The NAT/pass builders, PfNat.Plan (anchor, rules, kernel signatures), install/remove + the legacy-strip seam
  - id: anchor
    resource: src/IdNet.Core/Net/PfAnchor.cs
    title: The shared runtime anchor — names under com.apple/*, 0600 rule file, pfctl -a … -f load, -s rules/-s nat read-back and verify, -F all flush
  - id: linux-twin
    resource: src/IdNet.Core/Net/ExitNode.cs
    title: Linux reference (MASQUERADE + FORWARD chains, same overlay range)
---

# Purpose

A mesh member running `--exit-node` forwards other members' packets out its physical NIC — without source-NAT they carry 100.64.x.y sources no upstream accepts back from. On macOS the mechanism is **two rules loaded into the runtime pf anchor `com.apple/000.idnet-nat`** plus ip forwarding on: the pf twin of Linux' `ExitNode` iptables MASQUERADE, with no kernel development (plan desktop-platform-parity). Since issue #254 the install path never writes or reloads the host's `/etc/pf.conf`.

# How it works

- **The NAT line.** `nat on {wan} inet from 100.64.0.0/10 to any -> ({wan})` — pf's form of MASQUERADE: overlay sources leave as the WAN interface's own address. The range is the whole CGNAT block the overlay allocates from (`ExitNode.OverlaySpace`, shared constant) so every possible overlay address exits — a narrower rule would silently fail re-addressing.
- **The pass line.** `pass quick inet from 100.64.0.0/10 to any keep state` — new connections overlay→out only; replies ride the created states, so inbound-initiated flows into the mesh are never opened (the pf twin of Linux' RELATED,ESTABLISHED-only reverse rule).
- **The anchor load.** `Install()` resolves the WAN, enables runtime forwarding, calls `PfDnsRedirect.EnsurePfEnabled()` (pf OFF must not let the rules load into an inert anchor), then runs `PfNat.Plan(wan)` → `com.apple/000.idnet-nat` + `Block(wan)` + `[$"-> ({wan})", $"from {OverlaySpace}"]` through `PfAnchor.Apply`. The helper writes the block verbatim to a unique 0600 rule file in the client config directory (created 0700), loads it with `pfctl -a com.apple/000.idnet-nat -f <file>`, then reads the kernel back with `-s rules` and `-s nat`: `-s nat` must carry the pool target `-> ({wan})` and `-s rules` the overlay pass source `from 100.64.0.0/10`. A missing signature flushes the anchor and throws; the temp file is removed in `finally`. The anchor load replaces its previous content atomically, so re-installing over a crashed run or a changed uplink converges on one NAT rule — there is no strip-then-re-insert step. The host's `/etc/pf.conf` is never written or reloaded on this path.
- **Ordering.** The anchor is a child of the stock `anchor "com.apple/*"` wildcard the system file already attaches, named `000.idnet-nat` so it sorts before Apple's `0xx`/`2xx` children and is evaluated first. The old whole-file placement rule (#46 — a `nat` line must precede filter statements, so the block had to be inserted before Apple's `anchor "com.apple/*"`) no longer decides where our rules go: the anchor carries its own translation and filter lines. It is still why the install reads **both** kernel dumps back — a silently dropped translation rule would leave the exit node un-NATed. The #46 history is kept in [macOS client known pitfalls](../../clients/macos-client.md#known-pitfalls).
- **WAN resolution.** The exit node does not full-tunnel itself, so there is no server IP to resolve against — `MacNetConfig.ResolveDefaultInterface()` reads the interface from `route -n get default` before anything is touched; no uplink (null) fails fast with the remediation instead of loading rules onto an unknown interface.
- **Coexistence.** Each role owns its own anchor — `com.apple/000.idnet-nat` here and `com.apple/000.idnet` for the [leak guard](leak-guard.md) — so flushing or stripping one never touches the other. The DNS redirect is no longer a pf role at all (spec [#322](https://github.com/idchrono/id-network/issues/322): it is the active network service's DNS override, [macOS override](../system-dns/pf-dns-redirect.md)); its old `com.apple/000.idnet-dns` anchor is only flushed by `cleanup-routing` as upgrade debris. `EnsurePfEnabled` is shared: one pf daemon serves both anchors, and its probe is `pfctl -s info` (the macOS 26 report, #254: the old `sysctl net.inet.ip.fw.enable` probe answered "unknown oid" and issued a wrong enable decision).
- **Forwarding split.** Runtime `sysctl -w net.inet.ip.forwarding=1` happens in `Install()` (throws with stderr if it fails — NAT without forwarding would be silently broken); persistence across reboots belongs to the exit profile: `idnet-client-mac install-service --exit-node` appends `net.inet.ip.forwarding=1` to /etc/sysctl.conf once (append, never clobber — shared system file) and passes `--exit-node` through. Same split as Linux' ExitNode + install-service.

# Teardown & crash recovery

`Remove()` never throws: it flushes `com.apple/000.idnet-nat` (`pfctl -a com.apple/000.idnet-nat -F all`) so a crashed session's translation does not outlive the cleanup, then strips only this client's **pre-#254** exit-node marker block out of `/etc/pf.conf` and reloads that file only when the strip actually changed it. If macOS 26 refuses that whole-file reload, the strip is still on disk while the old kernel block survives until reboot; the anchor flush is unaffected (it needs no file reload). Since [#247](https://github.com/idchrono/id-network/issues/247) `Remove()` is also the role-off teardown: `MacPlatform.TeardownExitNodeNat()` runs it at the exit-role session's end, so the NAT anchor does not outlive the session. `MacPlatform.CleanupRouting()` runs the pf removals (DNS redirect, exit NAT, the leak guard, plus the cleanup-only `PfAppDirect` strip of a stale pair — see [macOS client](../../clients/macos-client.md#the-pf-blocks)) unconditionally, so `idnet-client-mac cleanup-routing` recovers a killed run.

# Dependencies & scope

- Called by the Engine only when `ExitNodeUnsupported is null` (now true on macOS) and the session starts with `--exit-node`; an exit node skips local routing entirely (`FullTunnel: false`, forwards instead).
- The anchor mechanics are shared (`PfAnchor`, see [leak-guard](leak-guard.md#dependencies)); the line/block builders (`NatLine`, `PassLine`, `Block`) are pure data asserted off-macOS by `PfNatTests`, and the load/verify/flush contract by `PfAnchorTests`. Execution needs root + a Mac and is not exercised here; a live macOS 26 run is the remaining manual check. This is a HIGH-base platform-integration surface: a wrong rule is host network state.
