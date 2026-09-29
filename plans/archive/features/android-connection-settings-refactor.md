---
type: feature
status: completed
created: 2026-09-24
completed: 2026-09-24 (d6c86b8)
---

# Android Connection Settings Refactor

## Status: Completed (2026-09-24 — d6c86b8)

## Summary

Move "full tunnel" and "apps" settings out of per-profile editing and into global connection settings on the main screen, so they apply uniformly regardless of which profile or chain is selected. Remove these fields from the Profile model entirely. Add the ability to edit chain name and hop selection in ProfileSettingsActivity.

## Context

- Currently `FullTunnel` (bool) and `Apps` (List<string>) live on the `Profile` record in `ProfileStore.cs` and are edited in `ProfileEditActivity.cs`.
- Chain connections (`ChainProfile`) already exist but have no editing capability after creation — only delete.
- Key files: `MainActivity.cs` (main screen with spinner, connect button, summary), `ProfileEditActivity.cs` (per-profile editor), `ProfileSettingsActivity.cs` (profile/chain management), `ProfileStore.cs` (data models + SharedPreferences persistence), `IdNetVpnService.cs` (consumes `ConnectionConfig.FullTunnel` and `AllowedApps`).
- `ConnectionConfig` record in `IdNetVpnService.cs` already accepts `FullTunnel` and `AllowedApps` — source of those values shifts from Profile to global settings.

## Scope

**Included:**
- New global connection settings persisted in SharedPreferences: `FullTunnel` (bool) and `AllowedApps` (List<string>).
- UI for full tunnel toggle and apps picker on `MainActivity` main screen.
- Remove `FullTunnel` and `Apps` from `Profile` record and all related serialization/migration.
- Remove full tunnel checkbox and apps row from `ProfileEditActivity`.
- Update `BuildConnectionConfig` and single-profile connect path in `MainActivity` to read from global settings instead of profile.
- Chain connect path already ignores per-profile full-tunnel/apps once globals are used.
- Add "Edit Chain" button in `ProfileSettingsActivity` that opens the existing New Chain dialog pre-filled with current chain data.
- Migration: existing profiles' `FullTunnel`/`Apps` values discarded; if any profile had `FullTunnel=true`, initialize global setting to true on first launch.

**Excluded:**
- Per-profile or per-chain overrides of full tunnel / apps.
- Any changes to `IdNetVpnService` connection logic beyond what naturally follows from changed inputs.
- Server-side changes.

## Acceptance Criteria

- [ ] `Profile` record no longer contains `FullTunnel` or `Apps` properties.
- [ ] `ProfileEditActivity` has no full tunnel checkbox or apps button/label.
- [ ] Global `FullTunnel` and `AllowedApps` are persisted in SharedPreferences under `"idnet"` prefs file.
- [ ] `MainActivity` displays a full tunnel checkbox and an apps picker row below the summary line, above the Connect button.
- [ ] Toggling full tunnel or changing apps immediately persists to global settings.
- [ ] Single-profile connect uses global `FullTunnel` and `AllowedApps` when building `ConnectionConfig`.
- [ ] Chain connect uses global `FullTunnel` and `AllowedApps` for both hops (hop 0 full-tunnel is already forced false in chain mode — this remains unchanged).
- [ ] "Edit Chain" button appears in `ProfileSettingsActivity` chains section when a chain is selected.
- [ ] Editing a chain allows changing its name and hop 0 / hop 1 selection via the same dialog layout as New Chain.
- [ ] Saving an edited chain updates the list and persists correctly.
- [ ] Migration: on first launch after update, if any existing profile had `FullTunnel=true`, global full tunnel defaults to true; otherwise false. Apps default to empty (ALL).
- [ ] Old profiles with `full_tunnel` or `apps` JSON keys still deserialize without error (System.Text.Json ignores unknown properties by default — verify).

## Approach

### 1. Global Settings Model

Add to `ProfileStore.cs`:
```csharp
public sealed record ConnectionSettings(bool FullTunnel, List<string> AllowedApps);
```
Persist under key `"connection_settings_json"` in the same `"idnet"` SharedPreferences file. Add `LoadConnectionSettings` / `SaveConnectionSettings` static methods.

### 2. Profile Cleanup

Remove `FullTunnel` and `Apps` properties from `Profile` record. System.Text.Json silently ignores unknown keys during deserialization, so old stored JSON with `"FullTunnel":true` or `"Apps":[...]` will not cause errors — the fields are simply dropped.

### 3. ProfileEditActivity Cleanup

Remove `_fullTunnel` CheckBox, `_appsLabel` TextView, apps row LinearLayout, `_selectedApps` field, `PickApps()` method, `OnActivityResult` handling for `PickAppsRequest`, `UpdateAppsLabel()`, and `ExtraSelectedJson` references. Remove `FullTunnel` and `Apps` from the `updated` Profile construction in `SaveAndReturn()`. Remove `PickAppsRequest` constant.

### 4. MainActivity UI

Below `_summary` TextView and above `_toggleBtn`, add:
- A `CheckBox` for full tunnel, initialized from `ProfileStore.LoadConnectionSettings(this).FullTunnel`. On checked change: save to global settings.
- A horizontal row with "Apps…" Button and a label TextView (same pattern as current ProfileEditActivity apps row). Button opens `AppPickerActivity` via `StartActivityForResult`. On result: save to global settings, update label.

Add `PickAppsRequest = 1` constant to MainActivity. Implement `OnActivityResult` for it.

Update `UpdateUi()` to refresh apps label text from global settings.

### 5. Connect Path Update

In `Connect()` (single-profile path): replace `p.FullTunnel` with global `FullTunnel`, `[.. p.Apps]` with global `AllowedApps`.

In `BuildConnectionConfig()`: accept `ConnectionSettings` parameter, use it instead of profile fields.

In `ConnectChain()`: hop 0's `FullTunnel` remains forced `false` (existing behavior). Hop 1's `FullTunnel` uses global setting. `AllowedApps` uses global setting applied at VpnService.Builder level (already how it works).

### 6. Chain Editing

In `ProfileSettingsActivity`, add "Edit Chain" button next to "Delete Chain" in the chain row. Enabled only when a chain is selected. Clicking it opens the same dialog as `NewChain()` but pre-populated: name field filled with current chain name, hop0Spinner/hop1Spinner set to current chain's hop indices. On save: update the existing `ChainProfile` in `_chains[_activeChain]`, persist, refresh.

### 7. Migration

In `ProfileStore.Load()`, before dropping old profile fields, scan all loaded profiles for any with `FullTunnel=true` or non-empty `Apps`. If found and no `"connection_settings_json"` exists yet, initialize global settings from the first such profile's values. Save immediately. This is a one-time migration.

Since `Profile` record will no longer have these properties, migration must happen during the same code change — read raw JSON or use a temporary record with those fields for migration only, then write back without them.

Simpler approach: use `JsonElement` or raw string inspection during Load to detect old values before deserializing into the new Profile shape.

## Risks & Open Questions

- **Migration data loss**: Users who had different full-tunnel/apps settings per profile will lose that granularity. Since the new design is explicitly global, this is intentional, but users should not be surprised. Consider a one-time Toast on migration: "Connection settings are now global".
- **SharedPreferences key collision**: New key `"connection_settings_json"` must not conflict with existing keys. Verified — current keys are `"profiles_json"`, `"active_profile"`, `"chains_json"`, `"active_chain"`, plus legacy flat keys.
- **UI layout on small screens**: Adding checkbox + apps row between summary and connect button increases main screen height. The existing ScrollView wrapper handles this, but verify on small devices.
- **Chain edit dialog reuse**: Extract the New Chain dialog construction into a shared method `ShowChainDialog(ChainProfile? existing = null)` to avoid duplicating layout code for create vs edit.

</content>