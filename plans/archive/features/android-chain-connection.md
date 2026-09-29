---
type: feature
status: completed
created: 2026-09-24
completed: 2026-09-24 (2315fe5, d6c86b8)
---

# Chain Connection for IdNet.Droid (Android)

## Status: Completed (2026-09-24 — 2315fe5, d6c86b8)

## Summary

Port the desktop client's chain connection (nested TUN) feature to the Android app (`IdNet.Droid`). The user composes a chain from exactly 2 existing profiles, connects, and all application traffic exits through the second server. Hop 0 uses the real `VpnService` tunnel; hop 1 uses a `LoopbackTun` pair with its sockets protected via hop 0's tunnel fd. Proxy mode is removed entirely. As part of this work, `FullTunnel` and `Apps` (split-tunnel allowlist) are moved out of the per-profile model into global connection settings on the main screen, applying uniformly to whichever profile or chain is active. Chains gain an Edit button in `ProfileSettingsActivity`. On any link failure the entire chain tears down and reconnects from scratch.

## Context

- Desktop chain connection is already implemented and completed (`plans/archive/features/chain-connection.md`, commit cc924cb). The approach document there is the reference design.
- Current Android architecture: single `MeshNode` ↔ single server, one `VpnService.Builder.Establish()` producing one `ParcelFileDescriptor` wrapped in `AndroidTun`. Two services exist: `IdNetVpnService` (real tunnel) and `IdNetProxyService` (no VPN icon, uses `LoopbackTun.CreatePair()` + `DrainTunAsync`). Proxy mode will be deleted.
- Key files: `IdNetVpnService.cs` (service lifecycle, `ConnectAsync`, `TeardownAsync`, `ConnectionConfig` record), `IdNetProxyService.cs` (to be deleted), `ProfileStore.cs` (Profile model + SharedPreferences persistence), `MainActivity.cs` (spinner + Connect/Disconnect toggle), `ProfileSettingsActivity.cs` (profile list management), `ProfileEditActivity.cs` (per-profile editor), `AndroidTun.cs` (ITun over ParcelFileDescriptor).
- Core enablers already exist: `MeshNode.Options.ProtectSocket` callback, `DeferredTun`, `LoopbackTun.CreatePair()`.
- Android constraint: only **one** `VpnService` tunnel can be active at a time. Hop 0 gets the real VpnService fd, hop 1 uses a `LoopbackTun` whose packets are drained into hop 0's mesh.
- `ConnectionConfig` record currently has a `ProxyMode` field. `Profile` has `ProxyMode`, `FullTunnel`, and `Apps` properties. `ProxyMode` must go. `FullTunnel` and `Apps` move to global settings.
- `ProtectSocket` on hop 0 calls `VpnService.Protect(int fd)`. On hop 1 it returns true without protecting.

## Scope

**Included:**
- New `ChainProfile` model: ordered list of exactly 2 profile IDs + label, persisted in SharedPreferences alongside existing profiles.
- UI: chain creation/editing/deletion in `ProfileSettingsActivity`, chain selection in `MainActivity` spinner alongside regular profiles, Connect/Disconnect.
- Global connection settings on `MainActivity`: Full tunnel checkbox and Apps button, persisted separately from profiles, applied to both single-profile and chain connections.
- Remove `FullTunnel` and `Apps` from `Profile` model and `ProfileEditActivity`.
- `IdNetVpnService` refactoring: support sequential 2-hop connect (`ConnectChainAsync`), cascading teardown (`TeardownChainAsync`), per-hop state reporting.
- Hop 0: real VpnService tunnel. Hop 1: `LoopbackTun` pair with drain task, `ProtectSocket` returns true.
- MTU adjustment for hop 1 accounting for nesting overhead.
- DNS handling: only hop 1's mesh DNS is exposed to the phone resolver.
- Remove proxy mode entirely: delete `IdNetProxyService.cs`, remove `ProxyMode` from `Profile` and `ConnectionConfig`, remove proxy UI, remove proxy start path from `MainActivity.Connect()`.
- State reporting: which hop is connecting/connected/failed surfaced via existing `StateChanged` event.

**Excluded:**
- Chains longer than 2 links.
- Partial recovery on link failure (always full reconnect).
- Server-side changes (pure client feature).
- Per-profile full-tunnel or apps overrides (these are now global).

## Acceptance Criteria

- [ ] User can create a chain of exactly 2 existing profiles via Profile Settings → New Chain.
- [ ] User can edit an existing chain's name and hop selection via Profile Settings → Edit Chain.
- [ ] Selecting a chain in the main screen spinner and pressing Connect brings up hop 0's VpnService tunnel, then establishes hop 1 through it; application traffic exits through the second server.
- [ ] Pressing Disconnect tears down both hops in reverse order; no orphaned state remains.
- [ ] If either hop fails during connection or loses connectivity mid-session, the entire chain disconnects and attempts a full reconnect.
- [ ] Full tunnel checkbox on MainActivity controls routing globally (applies to both single-profile and chain connections).
- [ ] Apps picker on MainActivity controls split-tunnel allowlist globally (applies to both single-profile and chain connections).
- [ ] `Profile` model no longer contains `FullTunnel` or `Apps` fields; `ProfileEditActivity` no longer shows them.
- [ ] Proxy mode is fully removed: `IdNetProxyService.cs` deleted, `ProxyMode` field gone from `Profile` and `ConnectionConfig`, no proxy UI remains.
- [ ] MTU is adjusted for hop 1 to account for nesting overhead; no fragmentation issues under normal load.
- [ ] DNS resolution works through the chain (hop 1's server-delivered DNS endpoint configured on the VpnService builder).
- [ ] Regular (non-chain) profiles continue to work identically — no regressions.
- [ ] Chain config persists across restarts; corrupted chain entries degrade gracefully (skip + log).
- [ ] Global connection settings (full tunnel, apps) persist across restarts.
- [ ] Network change callback (Wi-Fi ↔ LTE) triggers full chain reconnect, same as single-profile today.

## Approach

### 1. Data Model

Add `ChainProfile` record to `ProfileStore.cs`:
```csharp
public sealed record ChainProfile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "";
    public List<string> ProfileIds { get; init; } = [];
}
```

Remove `FullTunnel` and `Apps` from `Profile` record. Keep only identity/connection fields: `Name`, `Host`, `TcpPort`, `UdpPort`, `PskHex`, `Stealth`, `NodeKeyHex`, `ClientId`, `Network`, `DeviceName`.

Add global connection settings persistence to `ProfileStore`:
```csharp
private const string GlobalSettingsKey = "global_conn_settings";

public sealed record GlobalConnectionSettings(bool FullTunnel, List<string> Apps);
```
Persist as JSON in SharedPreferences alongside profiles/chains. Default: `FullTunnel = false`, `Apps = []`.

Extend `ProfileStore.Load`/`Save` to persist `List<ChainProfile>` under `"chains_json"`, active chain index under `"active_chain"`, and `GlobalConnectionSettings` under `"global_conn_settings"`. Migration: missing chains key → empty list; missing settings → defaults. Missing `FullTunnel`/`Apps` in old profiles → ignored silently.

The main screen spinner adapter merges profiles + chains into one display list. Prefix distinguishes them (e.g., "⛓ ChainName" vs "ProfileName").

### 2. ConnectionConfig Changes

Remove `ProxyMode` from `ConnectionConfig` record in `IdNetVpnService.cs`.

`FullTunnel` and `AllowedApps` remain in `ConnectionConfig` but are now populated from global settings rather than per-profile data:
```csharp
public sealed record ConnectionConfig(
    IPEndPoint ServerEp, IPEndPoint UdpEp, byte[] Psk, bool FullTunnel,
    IReadOnlyList<string>? AllowedApps = null, bool Stealth = false,
    string NodeKeyHex = null!, string NetworkId = null!, string Name = "");
```

For chain connections, use `ChainConnectionConfig`:
```csharp
public sealed record ChainConnectionConfig(string ChainName, ConnectionConfig Hop0, ConnectionConfig Hop1);
```

### 3. MainActivity Global Connection Settings UI

Add below the summary TextView, above the Connect/Disconnect button:

- **Full tunnel CheckBox**: toggled by user, saved immediately to `GlobalConnectionSettings` via `ProfileStore.Save`. When checked, all traffic routes through the tunnel. When unchecked, only overlay network traffic routes through it.
- **Apps Button + label**: opens `AppPickerActivity` (same flow currently in `ProfileEditActivity`). Selected packages saved to `GlobalConnectionSettings.Apps`. Label shows "via VPN apps: ALL" or "via VPN apps: N selected".

Both controls reflect current global settings on `OnResume`. When `Connect()` or `ConnectChain()` builds `ConnectionConfig`, they read `FullTunnel` and `Apps` from the loaded global settings, not from the profile.

Summary line updates: remove per-profile full-tunnel/apps display. Show only `{host}:{tcpPort} · udp {udpPort}` for profiles, `chain: {hop0} → {hop1}` for chains.

### 4. IdNetVpnService Refactoring

Replace single-node fields with arrays/lists for chain mode:
- `MeshNode?[] _nodes = new MeshNode?[2]`
- `CancellationTokenSource?[] _ctsArr = new CTS?[2]`
- `DeferredTun?[] _deferreds = new DeferredTun?[2]`
- `ITun?[] _tuns = new ITun?[2]` (hop 0 = AndroidTun, hop 1 = LoopbackTun)

New method `ConnectChainAsync(ChainConnectionConfig chainCfg)`:
1. Hop 0: identical to current `ConnectAsync` flow — create DeferredTun("idnet"), ProtectSocket calls `VpnService.Protect()`, StartAsync, wait for overlay IP, build VpnService.Builder with hop 0's address + routes, Establish(), attach AndroidTun. FullTunnel comes from `chainCfg.Hop0.FullTunnel` (populated from global settings).
2. Hop 1: create `LoopbackTun.CreatePair()` → `(tunA, tunB)`. Start drain task on `tunB`. Create MeshNode with `ProtectSocket: _ => true` (no-op protect). Call `StartAsync` on `tunA`. Wait for overlay IP. Do NOT call Builder.Establish() again.
3. DNS: read hop 1's mesh DNS and add it to the VpnService.Builder before Establish().
4. MTU: set hop 1's effective MTU to `Math.Max(1280, 1400 - 60)` = 1340.

Single-hop `ConnectAsync` remains the fast path when no chain is configured. It reads `FullTunnel` and `AllowedApps` from the `ConnectionConfig` built by `MainActivity.Connect()` using global settings.

### 5. Teardown

`TeardownChainAsync()`: cancel hop 1 first, dispose its node + LoopbackTun, then cancel hop 0, dispose its node + AndroidTun. Reverse order. Idempotent via `_tdGate` semaphore.

### 6. Error Handling

Any hop failure triggers `TeardownChainAsync()` followed by notification update. Chain-level failures cascade to full teardown. Reconnect strategy: tear down entirely, let the user press Connect again.

### 7. ProfileEditActivity Cleanup

Remove `_fullTunnel` CheckBox and its form addition. Remove `_appsLabel` TextView, the apps row LinearLayout, and `PickApps()`/`UpdateAppsLabel()` methods. Remove `FullTunnel = _fullTunnel.Checked` and `Apps = [.. _selectedApps]` from `SaveAndReturn()`. Remove `OnActivityResult` handling for `PickAppsRequest`. Remove related fields: `_appsLabel`, `_selectedApps`, `PickAppsRequest` constant.

### 8. ProfileSettingsActivity Chain Editing

Add "Edit Chain" button next to the existing "Delete Chain" button in the chains row. Enabled only when a chain is selected. Opens the same dialog as `NewChain()` but pre-populated with the chain's current name and hop selections. On save, updates the chain in-place in `_chains[_activeChain]` and persists.

Alternatively, tapping a chain item in the list could open the edit dialog directly (matching how tapping a profile selects it, but a long-press or dedicated button opens edit). Decision: use the explicit "Edit Chain" button for clarity.

### 9. Chain Deletion Safety

When deleting a profile, check if any chain references it. If so, show a warning that dependent chains will break. Do not prevent deletion, but surface the information. At connect time, validate chain hops exist and show clear error if not.

### 10. Notification

Chain connecting: `"idnet chain: connecting hop 1/2…"`. Connected: `"idnet chain: connected — {hop1_ip}"`. Failed: `"idnet chain: failed — {reason}"`.

### 11. Migration

On first launch after update, `ProfileStore.Load` encounters old profiles with `FullTunnel` and `Apps` in JSON. `System.Text.Json` ignores unknown properties by default, so old data deserializes cleanly (fields are dropped). Global settings default to `FullTunnel = false, Apps = []`. Users who relied on per-profile full-tunnel or apps settings need to reconfigure them globally once. This is acceptable for MVP.

## Risks & Open Questions

- **Android single-VpnService constraint**: Only one `Establish()` call succeeds at a time. Hop 1 cannot get its own VpnService tunnel. Using `LoopbackTun` avoids this but means hop 1's traffic enters hop 0's encrypted tunnel as plaintext inside the mesh — acceptable since hop 0 encrypts it again.
- **Routing hop 1's server address through hop 0**: Hop 1's TCP/UDP sockets to Server-B must route through hop 0's tunnel. Since `ProtectSocket` is a no-op for hop 1, Android's VpnService captures all traffic through hop 0. This works automatically in full-tunnel mode. In split-tunnel mode, hop 1's server IP must be added to the VpnService.Builder routes explicitly.
- **MTU reduction**: Static 60-byte overhead per hop may be conservative. Android's VpnService.Builder has `SetMtu()` (API 29+). Need to verify it affects the inner LoopbackTun or only the outer VpnService fd.
- **LoopbackTun drain thread**: Hop 1's `tunB` drain task must run continuously and handle cancellation cleanly. Existing `IdNetProxyService.DrainTunAsync` pattern is proven but needs adaptation (packets from tunB must enter hop 0's mesh routing, not be dropped).
- **Profile deletion while in a chain**: If a user deletes a profile referenced by a saved chain, the chain becomes invalid. Validate at connect time, surface clear error message.
- **Performance**: Double encryption and double serialization adds latency. Acceptable for 2 hops on mobile but should be benchmarked.
- **Update download during chain**: Update offers come from whichever server the node registers with. In chain mode, only hop 0's server offer is surfaced. Hop 1's update offer is ignored.
- **Global settings migration**: Users with different full-tunnel/apps per profile lose that granularity. Acceptable trade-off for simpler UX and chain support. Can revisit later if needed.
</content>