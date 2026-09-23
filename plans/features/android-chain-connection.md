---
type: feature
status: draft
created: 2026-09-24
---

# Chain Connection for IdNet.Droid (Android)

## Summary

Port the desktop client's chain connection (nested TUN) feature to the Android app (`IdNet.Droid`). The user composes a chain from exactly 2 existing profiles, connects, and all application traffic exits through the second server. Hop 0 uses the real `VpnService` tunnel; hop 1 uses a `LoopbackTun` pair with its sockets protected via hop 0's tunnel fd. Proxy mode is removed entirely from the Android client as part of this work. On any link failure the entire chain tears down and reconnects from scratch.

## Context

- Desktop chain connection is already implemented and completed (`plans/archive/features/chain-connection.md`, commit cc924cb). The approach document there is the reference design.
- Current Android architecture: single `MeshNode` ↔ single server, one `VpnService.Builder.Establish()` producing one `ParcelFileDescriptor` wrapped in `AndroidTun`. Two services exist: `IdNetVpnService` (real tunnel) and `IdNetProxyService` (no VPN icon, uses `LoopbackTun.CreatePair()` + `DrainTunAsync`). Proxy mode will be deleted.
- Key files: `IdNetVpnService.cs` (service lifecycle, `ConnectAsync`, `TeardownAsync`, `ConnectionConfig` record), `IdNetProxyService.cs` (to be deleted), `ProfileStore.cs` (Profile model + SharedPreferences persistence), `MainActivity.cs` (spinner + Connect/Disconnect toggle), `ProfileSettingsActivity.cs` (profile list management), `ProfileEditActivity.cs` (per-profile editor), `AndroidTun.cs` (ITun over ParcelFileDescriptor).
- Core enablers already exist: `MeshNode.Options.ProtectSocket` callback (called before connecting both UDP and TCP sockets), `DeferredTun` (buffers packets until the real tun is attached), `LoopbackTun.CreatePair()` (in-memory tun pair used by proxy service today).
- Android constraint: only **one** `VpnService` tunnel can be active at a time. Unlike desktop Linux where we create `idnet0` + `idnet1`, on Android hop 0 gets the real VpnService fd, and hop 1 must use a `LoopbackTun` whose packets are drained into hop 0's mesh (same pattern `IdNetProxyService` already uses, but with `ProtectSocket` binding to hop 0 instead of null).
- `ConnectionConfig` record currently has a `ProxyMode` field. `Profile` has `ProxyMode` property. Both must go.
- `IdNetProxyService.cs` exists solely for proxy mode. It gets deleted.
- `ProtectSocket` on hop 0 calls `VpnService.Protect(int fd)`. On hop 1 it must NOT call Protect (that would exempt from hop 0); instead it returns true without protecting, so sockets route through hop 0's VpnService tunnel naturally.

## Scope

**Included:**
- New `ChainProfile` model: ordered list of exactly 2 profile indices + label, persisted in SharedPreferences alongside existing profiles.
- UI: chain creation/editing/deletion in `ProfileSettingsActivity`, chain selection in `MainActivity` spinner alongside regular profiles, Connect/Disconnect.
- `IdNetVpnService` refactoring: support sequential 2-hop connect (`ConnectChainAsync`), cascading teardown (`TeardownChainAsync`), per-hop state reporting.
- Hop 0: real VpnService tunnel (existing flow). Hop 1: `LoopbackTun` pair with drain task, `ProtectSocket` returns true (no-op, letting traffic flow through hop 0's tunnel).
- MTU adjustment for hop 1 accounting for nesting overhead.
- DNS handling: only hop 1's mesh DNS is exposed to the phone resolver (via VpnService.Builder.AddDnsServer on hop 0's builder, using hop 1's DNS endpoint).
- Remove proxy mode entirely: delete `IdNetProxyService.cs`, remove `ProxyMode` from `Profile` and `ConnectionConfig`, remove proxy checkbox from `ProfileEditActivity`, remove proxy start path from `MainActivity.Connect()`, remove proxy state/event subscriptions from `MainActivity`.
- State reporting: which hop is connecting/connected/failed surfaced via existing `StateChanged` event.

**Excluded:**
- Chains longer than 2 links.
- Partial recovery on link failure (always full reconnect).
- Server-side changes (pure client feature).
- Per-app split tunnel on individual chain hops (the chain's allowed-apps list applies to the VpnService builder globally).

## Acceptance Criteria

- [ ] User can create a chain of exactly 2 existing profiles via Profile Settings → New Chain.
- [ ] Selecting a chain in the main screen spinner and pressing Connect brings up hop 0's VpnService tunnel, then establishes hop 1 through it; application traffic exits through the second server.
- [ ] Pressing Disconnect tears down both hops in reverse order; no orphaned state remains.
- [ ] If either hop fails during connection or loses connectivity mid-session, the entire chain disconnects and attempts a full reconnect.
- [ ] Full-tunnel mode works correctly through the chain (applied on the last hop's routes).
- [ ] Proxy mode is fully removed: `IdNetProxyService.cs` deleted, `ProxyMode` field gone from `Profile` and `ConnectionConfig`, no proxy UI remains, no proxy references in `MainActivity`.
- [ ] MTU is adjusted for hop 1 to account for nesting overhead; no fragmentation issues under normal load.
- [ ] DNS resolution works through the chain (hop 1's server-delivered DNS endpoint configured on the VpnService builder).
- [ ] Regular (non-chain) profiles continue to work identically — no regressions.
- [ ] Chain config persists across restarts; corrupted chain entries degrade gracefully (skip + log).
- [ ] Network change callback (Wi-Fi ↔ LTE) triggers full chain reconnect, same as single-profile today.

## Approach

### 1. Data Model

Add `ChainProfile` record to `ProfileStore.cs`:
```csharp
public sealed record ChainProfile(string Name, int Hop0Index, int Hop1Index);
```
Extend `ProfileStore.Load`/`Save` to persist `List<ChainProfile>` under a new SharedPreferences key `"chains_json"`. Migration: missing key → empty list.

The main screen spinner adapter merges profiles + chains into one display list. A separator or prefix distinguishes them (e.g., "⛓ ChainName" vs "ProfileName"). `_active` index logic extends to cover both lists, or a separate `_activeChain` nullable index is used.

### 2. ConnectionConfig Changes

Remove `ProxyMode` from `ConnectionConfig` record in `IdNetVpnService.cs:361`.

Add a `ChainHops` field (nullable):
```csharp
public sealed record ConnectionConfig(
    IPEndPoint ServerEp, IPEndPoint UdpEp, byte[] Psk, bool FullTunnel,
    IReadOnlyList<string>? AllowedApps = null, bool Stealth = false,
    string NodeKeyHex = null!, string NetworkId = null!, string Name = "",
    IReadOnlyList<ConnectionConfig>? ChainHops = null);
```
When `ChainHops` is non-null and has 2 elements, the service runs chain mode. The top-level fields represent hop 0; `ChainHops[1]` represents hop 1. Alternatively, pass both as a list and ignore top-level fields in chain mode.

### 3. IdNetVpnService Refactoring

Replace single-node fields (`_node`, `_deferred`, `_cts`) with arrays/lists for chain mode:
- `MeshNode?[] _nodes = new MeshNode?[2]`
- `CancellationTokenSource?[] _ctsArr = new CTS?[2]`
- `DeferredTun?[] _deferreds = new DeferredTun?[2]`
- `ITun?[] _tuns = new ITun?[2]` (hop 0 = AndroidTun, hop 1 = LoopbackTun)

New method `ConnectChainAsync(ConnectionConfig[] hops)`:
1. Hop 0: identical to current `ConnectAsync` flow — create DeferredTun("idnet"), ProtectSocket calls `VpnService.Protect()`, StartAsync, wait for overlay IP, build VpnService.Builder with hop 0's address + routes, Establish(), attach AndroidTun.
2. Hop 1: create `LoopbackTun.CreatePair()` → `(tunA, tunB)`. Start drain task on `tunB`. Create MeshNode with `ProtectSocket: _ => true` (no-op protect — sockets stay inside hop 0's VpnService tunnel). Call `StartAsync` on `tunA`. Wait for overlay IP. Do NOT call Builder.Establish() again (only one VpnService tunnel allowed). Configure hop 1's routes on the existing builder if needed (or rely on hop 0's full-tunnel default route capturing everything).
3. DNS: read hop 1's `_nodes[1].Dns` and add it to the VpnService.Builder before Establish() (replace hop 0's DNS if different).
4. MTU: set hop 1's effective MTU to `Math.Max(1280, 1400 - 60)` = 1340. Apply via `Builder.SetMtu()` if supported, or accept the kernel default.

Single-hop `ConnectAsync` remains the fast path when no chain is configured (unchanged logic, just not duplicated).

### 4. Teardown

`TeardownChainAsync()`: cancel hop 1 first, dispose its node + LoopbackTun, then cancel hop 0, dispose its node + AndroidTun. Reverse order. Idempotent via `_tdGate` semaphore (already exists).

### 5. Error Handling

Any hop failure triggers `TeardownChainAsync()` followed by notification update. Core's supervisor handles per-hop auto-reconnect; chain-level failures cascade to full teardown. Reconnect strategy: tear down entirely, let the user press Connect again (matching desktop behavior — no automatic chain retry loop beyond what MeshNode supervisor already provides per-hop).

### 6. UI Changes

**ProfileSettingsActivity**: Add "New Chain" button. Opens a dialog with two spinners (pick hop 0 profile, pick hop 1 profile) + name field. Saves to `ChainProfile` list. Chains appear in the list with a chain icon/prefix. Edit/Delete work on chains too.

**MainActivity**: Spinner adapter includes both profiles and chains. When a chain is selected, `Connect()` builds a `ConnectionConfig` with `ChainHops` populated and starts `IdNetVpnService`. Summary line shows "chain: HopA → HopB".

**ProfileEditActivity**: Remove `_proxyMode` CheckBox and its note TextView. Remove `ProxyMode = _proxyMode.Checked` from `SaveAndReturn()`.

**IdNetProxyService.cs**: Delete file entirely. Remove from `.csproj` if explicitly listed.

**MainActivity static helpers**: Remove `IdNetProxyService.StateChanged`, `IdNetProxyService.TunnelUp`, `IdNetProxyService.ConnectedIp`, `IdNetProxyService.UpdateOffer/File/Version/Status` references. `IsTunnelUp`, `GetConnectedIp`, etc. simplify to single-source reads from `IdNetVpnService`.

### 7. Notification

Chain connecting: `"idnet chain: connecting hop 1/2…"`. Connected: `"idnet chain: connected — {hop1_ip}"`. Failed: `"idnet chain: failed — {reason}"`.

## Risks & Open Questions

- **Android single-VpnService constraint**: Only one `Establish()` call succeeds at a time. Hop 1 cannot get its own VpnService tunnel. Using `LoopbackTun` avoids this but means hop 1's traffic enters hop 0's encrypted tunnel as plaintext inside the mesh — acceptable since hop 0 encrypts it again. This differs from desktop where each hop gets a real kernel TUN.
- **Routing hop 1's server address through hop 0**: Hop 1's TCP/UDP sockets to Server-B must route through hop 0's tunnel. Since `ProtectSocket` is a no-op for hop 1, Android's VpnService captures all traffic (including hop 1's control plane sockets) through hop 0. This works automatically in full-tunnel mode. In split-tunnel mode, hop 1's server IP must be added to the VpnService.Builder routes explicitly.
- **MTU reduction**: Static 60-byte overhead per hop may be conservative. Android's VpnService.Builder has `SetMtu()` (API 29+). Need to verify it affects the inner LoopbackTun or only the outer VpnService fd. May need PMTUD follow-up.
- **LoopbackTun drain thread**: Hop 1's `tunB` drain task must run continuously and handle cancellation cleanly. Existing `IdNetProxyService.DrainTunAsync` pattern is proven but needs to be adapted (it currently drops all packets; for chain, packets from tunB must enter hop 0's mesh routing).
- **Profile deletion while in a chain**: If a user deletes a profile referenced by a saved chain, the chain becomes invalid. Options: prevent deletion of referenced profiles, auto-remove broken chains, validate at connect time and show error. Decision: validate at connect time, surface clear error message.
- **Performance**: Double encryption (hop 0 mesh + hop 1 mesh) and double serialization adds latency. Acceptable for 2 hops on mobile but should be benchmarked.
- **Update download during chain**: Update offers come from whichever server the node registers with. In chain mode, only hop 0's server offer is surfaced (matching desktop). Hop 1's update offer is ignored to avoid confusion.
