---
type: feature
status: completed
created: 2026-10-28
updated: 2026-10-28
---

# Traffic rules: "App groups" → "App rules", section and per-group on/off switches, unmatched-traffic target on top

## Status: Completed (2026-10-28 — c724dda)

> Implemented in c724dda — see [Implementation Result](#implementation-result); manual deployment-time checks remain.

## Summary

This plan reworks the Routing → Traffic rules sub-tab in four ways:

1. Rename the **App groups** section to **App rules**.
2. Give each section, **App rules** and **Domain rules**, its own on/off switch.
3. Give every individual group, both app groups and domain groups, its own enable/disable switch.
4. Move the read-only **"unmatched traffic → (picked on the Connection page)"** line out of Domain rules to the top of the
   sub-tab, right under the Save / Discard bar, because it is the fallback for both sections.

**What "off" means.** A disabled section or group keeps all of its apps and rules, stored, visible and editable, but none of
them apply.
- An app in a disabled app group, or in any group while App rules is off, is treated as if it were in no group: it follows
  the domain rules and then the Connection page target.
- A rule in a disabled domain group, or in any group while Domain rules is off, never matches. It also no longer asks for
  DNS observation.

**Why.** Today the only way to "pause" a rule is to delete it, or to switch the whole route mode to Mesh only, which also
drops the tunnel.

All switches are drafts, like every other control on the sub-tab: the one Save / Discard bar persists or reverts them.

## Context

- **The sub-tab.** It lives in `src/IdNet.Client.Core/Web/ui/src/pages/routing/TrafficRulesPanel.tsx`:
  - one bar, `#traffic-rules-bar`;
  - `AppGroupsEditor` above `ExitRulesEditor`;
  - one merged hint.

  It came from the plan `traffic-rules-app-groups` (archived 2026-10-27, 63867ac). The macOS part is the open plan
  [`macos-app-groups`](macos-app-groups.md). That plan touches the same backend readers but no UI wording, so it does not
  conflict with this one; whichever lands second rebases.
- **The unmatched-traffic mirror.** Today it is the `label[for=exit-default]` + `input#exit-default` (readonly) block inside
  `ExitRulesEditor.tsx` (`:158-167`). It sits under the Domain rules head, between the inert hint and the rules table. Its
  value comes from `unmatchedTargetLabel(defaultId, gateways)`, and its title text explains auto / local / node.
  `route-mode.test.tsx:396-411` asserts its label and its value.
- **The retired master switch.** Commit `8c2ecbe` added a domain-rules master switch:
  - the top-level key `ExitRulesEnabled` in `routing.json` (null = on);
  - `RoutingSettings.ExitRoutingEnabled` / `SetExitRoutingEnabled`;
  - a checkbox in the old UI;
  - `exit-rules enable|disable` on the CLI.

  When off, it emptied the shared `ExitRoutingPolicy`. Plans `route-mode-selector` (bda23b8) and
  `full-tunnel-app-domain-rules` (b652ffd) retired it in favour of the route mode. What is left of it today:
  - The key is still read and written verbatim (`RoutingSettings.cs:717,750,825,849,1160`).
  - `GET /api/routing` still returns `exitRulesEnabled` and `PUT` still accepts it (`RoutingApi.cs:41,188-191`), but nothing
    reads it.
  - `exit-rules enable|disable` exits 2 with "replaced by route modes" (`ExitRulesCommand.cs:98-102`).
  - `route-mode.test.tsx:378` asserts that there is no `#exit-enabled`.

  There has never been a switch for app groups or for single groups.
- **Group records.** These are the records the switches will extend.
  - Domain groups are the public `ExitNodeGroup(Name, Gateway)` (`ExitRoutingPolicy.cs:18`). It is serialized directly into
    `ExitNodes.Groups`.
  - App groups are `AppGroup(Name, Gateway, Apps)` (`ExitRoutingPolicy.cs:25`). On disk they are stored as
    `AppGroupDto(Name, Gateway, Apps)` (`RoutingSettings.cs:467`, read leniently by `ReadAppGroups` `:779`).
  - The API has its own `ExitGroupDto(Name, Gateway)` and `AppGroupDto` (`RoutingApi.cs:19,23`).
  - Rules reference their group by name. `AppliedRules` (`RoutingSettings.cs:429`) compiles only the rules whose group
    resolves; it is used by `ApplyPolicyLocked` and by the route-mode inference.
- **Domain rules: one gate.** `RoutingSettings.ApplyPolicyLocked` (`RoutingSettings.cs:420-425`) calls
  `Policy.Set(default, AppliedRules(..), applied.Count > 0 || _observeDns == true)`.
  - Everything downstream reads that policy: the Engine candidates and rule gateways (`Engine.cs:710-712`), the observation
    wish (`:979`, `:1058`), and the `LocalExitRouter` "this device" carve-outs (`LocalExitRouter.cs:133`).
  - A save already re-applies the policy live through `Policy.Changed` → `Engine.OnExitRoutingChanged`
    (`Engine.cs:301-321`).
  - The policy also carries `Default`, which is the Connection page target. It must survive every switch.
- **App rules: several readers.**
  - `DesktopApp.SessionAppRoutes()` (`DesktopApp.cs:100-107`, via `AppRoutes.From`) feeds:
    - Linux: `LinuxPlatform.CurrentAppRoutes` / `AppModeApps` / `BeginAppSession`. The `LinuxAppScopeWatcher` re-reads them
      within 5 s.
    - macOS: the `MacPlatform` provider → `AppFlowGatewayResolver`.
    - Android: `AppHost.cs:80,84` → `AppVpnMembership.For`.
  - Three connect-time helpers read `RoutingSettings` directly:
    - `ConnectRouteMode` (`:544-564`, which falls back to mesh on Android when `TunnelApps` is empty);
    - `ConnectAppsOnlyVpn` (`:570`);
    - `ConnectAppMode` (`:578-580`, macOS).
  - The existing semantics are reused unchanged. Going from "any app in any group" to "none", or back, applies at the next
    connect. Any other app-group edit inside a live app-mode session applies within seconds.
- **Web UI store** (`store.ts`).
  - The working set is `appGroups` / `exitGroups` / `exitRules`, plus the `exitSaved` snapshot.
  - Dirty tracking is `isTrafficDirty`. It lives in `utils.ts:321-343`, is memoised on references, and its `sameGroups`
    compares only `name` and `gateway`. `isAppGroupsDirty` is the app-side counterpart.
  - Discard is `discard-exit-edits`.
  - Save is `App.tsx` `saveTrafficRules` (`:221-250`), which sends one `PUT /api/routing {exitNodes:{…}}` built by
    `wireExitNodes` / `wireAppGroups`.
  - Several places phrase things as "any app in any group": `trafficSavedMessage`, `nextConnectRouteMode` /
    `routeModePending` (`utils.ts:88-102,359-382`), and the AppGroupsEditor's Android "only the mesh" warning.
  - The DNS observation panel counts rules as `exitRules.length` (`DnsObservationPanel.tsx:10-14`).
  - The group header rows are `GroupHeaderRow.tsx` (domain groups: fold, name, gateway select, ↑/↓, delete) and
    `AppGroupHeaderRow.tsx` (app groups: fold, name, gateway, count, delete).
- **No Switch component exists.** Every on/off control in the SPA is a checkbox:
  - section-level ones sit in a `label.toggle-line` (`style.css:144`), for example `#observe-dns` in
    `CaptureTable.tsx:173-187`;
  - `#observe-dns` saves immediately through `useOptimisticRoutingFlag`, which is a different model from the
    draft-and-save bar this plan uses.
- **Decisions taken with the user on 2026-10-28:**
  - The rename covers the section and its texts only.
  - Switches are drafts saved by the bar.
  - An "off" section stays editable and shows a dim note.
  - The CLI gets `exit-rules on|off` for domain rules.
  - Enable/disable is added **per group** (app groups and domain groups), not per rule or per app.
  - The unmatched-traffic line moves **under the bar, above App rules**.

## Scope

**In:**

- **Wording.** "App groups" becomes "App rules" in user-visible text:
  - the section `<h3>`, in both the active and the unavailable variant;
  - the bar subtitle and the discard-confirm text;
  - the merged hint, including `#traffic-hint-macos` and the per-OS paragraphs;
  - the Android-only and unavailable lines;
  - the post-save toast (`trafficSavedMessage`).

  The section button "+ new app group" becomes "+ new group", mirroring Domain rules; its id `new-app-group` stays. Texts
  about ONE group keep the words "app group" (the new-group modal, the delete confirm), because they name a group inside
  App rules.
- **Unmatched-traffic line on top.**
  - The `label[for=exit-default]` + `input#exit-default` block moves out of `ExitRulesEditor`. It becomes a small component
    in `TrafficRulesPanel`, rendered between `TrafficRulesBar` and `AppGroupsEditor`.
  - The ids, value, title and label text stay. It subscribes to its own tiny slice (the default target and the gateways),
    so it does not re-render the editors.
  - It shows in every state, including Mesh only and hosts without apps, because it is a read-only mirror.
- **Section switches.**
  - `#app-rules-enabled` sits in the App rules head and `#domain-rules-enabled` in the Domain rules head.
  - Each is a checkbox in a `label.toggle-line` labelled "on", with ApplyBadges matching its effect.
  - Storage: new top-level keys `AppRulesEnabled` and `DomainRulesEnabled` (`bool?`, missing = on, written only when
    false).
- **Group switches.**
  - Every group header row (`GroupHeaderRow`, `AppGroupHeaderRow`) gets a checkbox. Its accessible name is
    "enable group <name>"; its id is minted on the uid, like the other row controls.
  - A disabled group's row gets an `off` class (dimmed) and a small "off" tag. Its member rows dim too.
  - Storage: an optional `Enabled` (`bool?`, missing = on, written only when false) on `ExitNodeGroup`, `AppGroup` and both
    `AppGroupDto`s / `ExitGroupDto`, in `routing.json` (`ExitNodes.Groups[]`, `ExitNodes.AppGroups[]`) and in the API
    (`exitNodes.groups[].enabled`, `exitNodes.appGroups[].enabled`).
  - A disabled app group's apps still count as members, so the rule "an app is in at most one group" keeps holding. Name
    uniqueness and validation are unchanged.
- **Effective application.** A rule or app applies only when its section is on AND its group is on.
  - Domain: `AppliedRules` skips rules of disabled groups, and returns nothing at all while Domain rules is off. The
    observation wish counts only applied rules, plus `ObserveDns`. `Default` is unchanged.
  - Apps: an "active app groups" view (section on → the enabled groups; section off → none) feeds every app-route reader.
- **API.**
  - `GET /api/routing` returns `appRulesEnabled` and `domainRulesEnabled` (effective booleans) and an `enabled` boolean on
    every group.
  - `PUT` accepts all of them. Present means set, absent means keep (a group without `enabled` = on). A wrong type is a 400
    that writes nothing.
  - `POST /api/routing/check` honours the group flags, because it uses the same compile, so a rule in an off group never
    matches in the test field. While the draft's Domain rules switch is off, the result line gets a "domain rules are off —
    not applied" suffix.
- **CLI.**
  - `exit-rules on|off` sets the Domain rules switch, and `enable|disable` become aliases of `on|off`.
  - `exit-rules list` shows "(off — kept, not applied)" for the section and an "(off)" marker on each disabled group.
  - The usage and help texts are updated.
- **Web UI state.**
  - The section flags join the working set, `exitSaved`, `isTrafficDirty` (including its memo key), discard and the save
    body.
  - The group `enabled` field joins `ExitGroup` / `WireAppGroup`, the store actions, `sameGroups` / `sameAppGroups`,
    `wireExitNodes` / `wireAppGroups` and `routingCheckBody`.
  - Everything worded around app groups switches to the effective view ("section on AND group on AND has apps"): the toast,
    `nextConnectRouteMode` / `routeModePending`, `tunnelApps` callers and the Android mesh-only warning.
  - The DNS observation panel counts only effectively applied saved rules.
- **Tests and docs.** Web tests, C# tests and goldens, plus knowledge-base updates. The history notes record that the retired
  switch's idea is back under new keys.

**Out:**

- Renaming components, types, store keys or JSON keys (`AppGroupsEditor`, `appGroups` and `ExitNodes.AppGroups` stay).
- Removing the retired `ExitRulesEnabled` key. It stays read and written verbatim; this is the same deferral as in
  `full-tunnel-app-domain-rules`.
- Enable/disable for single domain rules or single member apps (group level only, as decided).
- CLI commands to toggle a single group, and any CLI for app rules (none exists today). The CLI only displays group state.
- A reusable Switch component or new toggle styling. The existing checkbox pattern is used.
- The stale `full|apps|domains|mesh` route-mode help in the three `Program.cs` files. That is a separate cleanup.

## Acceptance Criteria

- [x] **Rename.** The sub-tab shows **App rules**, not "App groups", in the section head, the bar subtitle, the hint, the
      toasts and the unavailable line, and its add-group button reads "+ new group". No user-visible "App groups" remains
      in the client SPA.
- [x] **Unmatched-traffic line.** "unmatched traffic → (picked on the Connection page)" (`#exit-default`, the same value and
      title) is the first block under the Traffic rules bar, above App rules.
  - It no longer appears inside Domain rules.
  - It shows in Mesh only and on hosts without App rules.
  - It follows a change of the Connection page target without a reload.
- [x] **Section switches.** App rules and Domain rules each have a switch in their head.
  - The switch is checked by default and on every upgraded profile.
  - Flipping it marks the sub-tab dirty and lights the nav dot.
  - Discard reverts it, and Save persists it in the same single PUT as the rest.
  - A page reload shows the saved state.
- [x] **Off section.** A switched-off section keeps its table visible and editable and shows a dim line, `#app-rules-off`
      or `#domain-rules-off`: "off — kept, not applied; switch on and save to apply". Edits made while off are saved and
      survive turning the section back on.
- [x] **Group switches.** Every app group and domain group header row has a checkbox, checked by default.
  - Unchecking it dims the group and its members and shows "off".
  - Its apps or rules stay editable, movable and deletable.
  - The change is a draft like any other: dirty, discard and Save all apply, and it survives a reload.
- [x] **Disabled controls.**
  - In Mesh only, every switch (section and group) is disabled together with the rest of the section.
  - Where Domain rules are inert (Android), the Domain rules section switch and the domain group switches are disabled, with
    the existing inert hint.
  - On a host without `platform.apps`, the App rules section shows its unavailable line and no switches.
- [ ] **Domain behaviour in a live Full tunnel session, after Save.**
  - A rule in a disabled domain group never matches: its domains go to the next matching rule or the unmatched target, and
    its "this device" carve-outs are gone.
  - With Domain rules off, no rule matches at all, and DNS observation stops unless capture's "observe" is on.
  - The unmatched target is unaffected.
  - All of this applies without a reconnect, and switching back on restores it live.
  - The "test domain" field skips disabled groups, and it says "domain rules are off" while the draft switch is off.
- [ ] **App behaviour after Save.** The apps of a disabled app group, or of every group while App rules is off, behave as if
      they were in no group:
  - Linux: no scope marking for them, or no app mode at all when none remain.
  - macOS: no app-mode verdict for them.
  - Android: VPN membership as without them, including the existing "this device target + no tunnel apps → mesh" fallback
    and its UI warning, computed from the draft.

  Timing follows today's rules: "any app active vs none" applies at the next connect, and other changes apply live on Linux
  and macOS. The post-save toast names the right timing. The stored groups are untouched, and re-enabling restores them.
- [x] **File compatibility.**
  - A `routing.json` without the new keys or fields loads with everything on. It is rewritten without them unless something
    is off.
  - An old file carrying `ExitRulesEnabled: false` does NOT turn Domain rules off.
  - An older build reading a file that has `Enabled: false` on a group ignores the field. This is acceptable: the downgrade
    applies the group, and is documented.
- [x] **API.**
  - `GET /api/routing` returns `appRulesEnabled` / `domainRulesEnabled` and `enabled` on every domain and app group.
  - `PUT` with a non-boolean value for any of them is a 400 that writes nothing.
  - An absent section key keeps the stored value, and an absent group `enabled` means on.
- [x] **CLI.**
  - `idnet-client-<os> exit-rules off` / `on` toggle Domain rules, and a running client hot-reloads the change.
  - `enable|disable` work as aliases.
  - `exit-rules list` shows the section state and marks disabled groups.
- [ ] **Tests and build.**
  - Web tests pass: `app-groups.test.tsx`, `exit-rules.test.tsx`, `route-mode.test.tsx`, `utils.test.ts`, `store.test.ts`,
    `apply-semantics.test.tsx`.
  - C# tests pass: `RoutingSettingsTests`, `DesktopWebApiTests`, `RouteModeEngineTests`, `RouteModeCliTests`, `AppRoutesTests`,
    `ExitRoutingTests`, `ApiContractGoldenTests` with its goldens.
  - The full `dotnet test` and `npm test` pass.
  - `npm run build` regenerates `Web/static/index.html`, and the build has zero warnings.
- [x] **Knowledge base.** It describes the switches and the new placement: `routing-settings.md`, `route-modes.md`,
      `exit-node-domain-routing.md`, `desktop-client.md`, `android-client.md`, `macos-client.md`, `log.md`.

## Approach

Before editing any C# symbol below, run GitNexus `impact` (upstream) on it and report the risk. Treat UNKNOWN as unresolved
and confirm it with a text search. Follow TDD: write tests first, layer by layer.

1. **Storage (`RoutingSettings.cs`, `ExitRoutingPolicy.cs`).**
   - Section flags:
     - Add `_appRulesEnabled` and `_domainRulesEnabled` (`bool?`, null = on).
     - Add `FileShape.AppRulesEnabled` / `DomainRulesEnabled` (`WhenWritingNull`; persist `false` only).
     - Read them in `TryLoadAll` / `LoadAll` / `ReloadFromDisk`.
     - Pass them through all three `FileShape` constructions: `Save` `:823`, `PersistLocked` `:849`,
       `SeedFromLegacyProfiles` `:1158`.
     - Add public getters and `SetAppRulesEnabled(bool)` / `SetDomainRulesEnabled(bool)`, modelled on `SetObserveDns`. The
       domain setter calls `ApplyPolicyLocked`.
   - Group flags:
     - Add `[JsonIgnore(WhenWritingNull)] bool? Enabled = null` to `ExitNodeGroup` and `AppGroup`, plus a computed
       `IsEnabled => Enabled != false`.
     - Add `Enabled` to the file `AppGroupDto`, and carry it in `ReadAppGroups` and `BuildBlock` (`:861`).
     - Normalise `true` to null on write, so the file shape stays unchanged for enabled groups.
     - Group equality and fingerprint code must include the flag. Check the `ExitRoutingPolicy` fingerprint and every
       `Name`/`Gateway`-only comparison with `impact`.
   - Extend `MergeExitBlock`, or add a sibling setter called from the same PUT, so that the web save writes the section
     flags in the same validated write as the groups and rules.
   - `AppliedRules`: skip rules whose resolved group is disabled. `ApplyPolicyLocked` becomes
     `applied = DomainRulesEnabled ? AppliedRules(..) : []`. The observation wish stays
     `applied.Count > 0 || _observeDns == true`, and `Default` is unchanged. Check the route-mode inference caller: old files
     carry no flags, so its result does not change.
   - Add an `ActiveAppGroups` view (`AppRulesEnabled ? _appGroups.Where(g => g.IsEnabled) : []`) and `ActiveTunnelApps`.
     `AppGroups` / `TunnelApps` stay the stored values for the API and UI.
   - The `AllowedApps` file mirror writes the ACTIVE tunnel apps, so a downgraded build honours the off states for the apps
     it knows. That is safe, because `ReadAppGroups` migrates `AllowedApps` only when `ExitNodes.AppGroups` is absent.
2. **App-route readers (`DesktopApp.cs`).**
   - `SessionAppRoutes()` passes `Routing.ActiveAppGroups`.
   - `ConnectRouteMode`, `ConnectAppsOnlyVpn` and `ConnectAppMode` read the active views.
   - Android `AppHost` membership goes through `SessionAppRoutes()` and needs no change.
   - Re-check with `impact` that no other reader of `AppGroups` / `TunnelApps` / `AllowedApps` decides routing. Live
     semantics are exactly today's "empty vs non-empty" ones.
3. **API (`RoutingApi.cs`).**
   - GET adds `appRulesEnabled` / `domainRulesEnabled` and `enabled` per group, always as a boolean.
   - PUT parses the section flags as optional booleans in the validation phase. It also parses `enabled` in `ExitGroupDto`
     and in the API `AppGroupDto` (`HostAppGroups` carries it). A wrong type is a 400 before any write. Everything is
     applied with the `exitNodes` merge.
   - `POST /api/routing/check` compiles with the group flags. It returns a `rulesOff` boolean when the body's
     `domainRulesEnabled` is false, and the UI renders the suffix.
   - `exitRulesEnabled` stays as it is.
   - Update the goldens (`routing-default.json`, `routing-put-full.json`, and the check goldens if any) and
     `ApiContractGoldenTests`.
4. **CLI (`ExitRulesCommand.cs`).**
   - Add `on|off`, with `enable|disable` as aliases, replacing the "replaced by route modes" error. Print that the change
     applies live to a running client in Full tunnel.
   - `list` prints the section state and an "(off)" marker per disabled group.
   - `add` into a disabled group works and says the group is off.
   - Update the usage text, the `exit-rules` help lines in the Linux, Mac and Windows `Program.cs`, and `RouteModeCliTests`,
     which asserts the old rejection.
5. **Web UI state.**
   - `types.ts`:
     - `RoutingResponse.appRulesEnabled?` / `domainRulesEnabled?`;
     - `ExitGroup.enabled` and `WireAppGroup.enabled` (absent → true on load);
     - the check response's `rulesOff?`.
   - `store.ts`:
     - working-set `appRulesEnabled` / `domainRulesEnabled` (default `true`) and their copies in `exitSaved`;
     - actions `set-app-rules-enabled`, `set-domain-rules-enabled`, `set-group-enabled {uid, on}` and
       `set-app-group-enabled {uid, on}`;
     - `routing-settings` snapshots everything, and `discard-exit-edits` restores it.
   - `App.tsx`:
     - `refreshRoutingSettings` maps all fields, treating absent as `true`.
     - `saveTrafficRules` puts each section flag into the PUT body when it differs from `exitSaved`, and sends the group
       flags through the wire builders.
   - `utils.ts`:
     - `sameGroups` / `sameAppGroups` compare `enabled`.
     - `isTrafficDirty` compares the section flags, which also join its memo key.
     - `isAppGroupsDirty` covers the app section flag.
     - `wireExitNodes` / `wireAppGroups` / `routingCheckBody` emit `enabled: false` only for disabled groups.
     - A new `activeAppGroups(draft|saved)` helper drives `trafficSavedMessage`, `nextConnectRouteMode`,
       `routeModePending` and the `tunnelApps` callers.
   - Update `__tests__/fakeServer.ts` (the stateful PUT merge) and `demo/fixtures.ts`, including one disabled group of each
     kind for the demo.
6. **Web UI components.**
   - `TrafficRulesPanel.tsx`:
     - A new `UnmatchedTargetLine`, which is the moved `exit-default` label + input with its own `useStore` slice, rendered
       between `TrafficRulesBar` and `AppGroupsEditor`.
     - The bar subtitle becomes "app rules first, then the domain rules — …".
     - The discard confirm mentions the switches.
     - The hint paragraphs change: "App rules come first", the per-OS wording, plus one sentence on section and group
       switches.
     - The header comment is updated.
   - `ExitRulesEditor.tsx`:
     - Remove the `exit-default` block and the `defaultId` / `unmatchedTargetLabel` slice it no longer needs.
     - Add `input#domain-rules-enabled` in the head, disabled when `inert`, with a `live` ApplyBadge.
     - Add the `#domain-rules-off` dim line.
     - Render the test result's "domain rules are off" suffix.
     - Update the header comment, which says "the master switch is gone".
   - `AppGroupsEditor.tsx`:
     - `<h3>App rules` in both variants.
     - `input#app-rules-enabled` in the head, disabled when inert, keeping the `next-connect` / `live` badges.
     - The `#app-rules-off` dim line.
     - The button text "+ new group".
     - The Android warning computed from `activeAppGroups(draft)`.
     - Member rows of a disabled group get the dim class.
   - `GroupHeaderRow.tsx` / `AppGroupHeaderRow.tsx`:
     - A checkbox before the name (`aria-label "enable group <name>"`), disabled when inert.
     - Dispatches `set-group-enabled` / `set-app-group-enabled`.
     - When off, the row gets the `off` class and the "off" tag.
   - `style.css`: an `.rt tr.off` dim rule, reusing the existing `--dim` tokens, with nothing new in the design system.
   - `DnsObservationPanel.tsx`: count only the effectively applied saved rules.
   - Run `npm run build` to regenerate `Web/static/index.html`.
7. **Tests.** Write them first for each layer.
   - C#:
     - Section and group flag round-trip, absent fields, and the omission of the key and field when on.
     - Hot reload.
     - A file with `ExitRulesEnabled:false` keeps Domain rules on.
     - `AppliedRules` skips disabled groups, and Domain off empties the applied set while keeping `Default` and the
       observe-only wish.
     - `ActiveAppGroups` under every on/off combination.
     - With App off or a disabled group, `SessionAppRoutes` / `ConnectAppMode` / `ConnectAppsOnlyVpn` /
       `ConnectRouteMode` behave as if the group were absent.
     - API GET/PUT/check: 400 on a wrong type, absent = keep, group `enabled` round-trip, check skips off groups.
     - CLI on/off/list/aliases.
   - Web:
     - The rename assertions (`app-groups.test.tsx:108,608`, `route-mode.test.tsx:402`).
     - `#exit-default` is the first block under the bar and is absent from `#exit-rules` (`route-mode.test.tsx:396-411`).
     - Section and group switches toggle dirty, discard and the save body.
     - The off notes and dim rows, with editing still possible while off.
     - Switches are disabled in mesh, when inert, and when apps are unavailable.
     - The toast and next-connect wording use the effective view.
     - The check suffix, and the observation count.
     - `route-mode.test.tsx:378` keeps asserting that there is no `#exit-enabled`.
8. **Knowledge base.** Update it through the `knowledge-base` skill: the files listed in the acceptance criteria, plus the
   `troubleshooting` skill's `ExitRulesEnabled` line if its wording implies a live switch.

## Alternatives Considered

- **Reviving the retired `ExitRulesEnabled` key for Domain rules.** It is already plumbed through storage, the API
  (`exitRulesEnabled`) and the goldens. Rejected because files written before bda23b8 can still carry a stale `false` that
  has been ignored since then. Reviving the key would silently switch such a user's domain rules off on upgrade. A new key
  starts from a clean "missing = on".
- **Switches that save immediately**, like `#observe-dns` with `useOptimisticRoutingFlag`. Rejected by the user: everything
  else on the sub-tab is a draft behind the one Save bar.
- **A read-only or collapsed table while off.** Rejected by the user. Editable with a dim note lets rules be prepared
  before they are turned on.
- **Enable/disable per single rule or per member app, alone or together with groups.** Rejected by the user in favour of
  group level. Groups already carry the gateway, so "turn this route off" maps onto a group, and per-row switches would
  crowd the table at phone width.
- **Keeping the unmatched-traffic line in Domain rules, at the top of that section.** Rejected by the user. The target is
  the fallback for App rules as well, so it belongs above both sections.
- **Emptying groups or rules instead of a flag.** That loses the user's configuration, which is exactly what the switches
  exist to avoid.
- **A full rename including code identifiers.** Rejected by the user: a large diff with no user-visible benefit, and the
  JSON keys would need compatibility shims.

## Risks & Open Questions

- **Many app-route readers.** If one of `SessionAppRoutes`, `ConnectRouteMode`, `ConnectAppsOnlyVpn` or `ConnectAppMode`
  is missed, disabled apps stay half applied on one platform. Run `impact` on `AppGroups`, `TunnelApps` and `AllowedApps`
  and confirm every caller before editing.
- **`ExitNodeGroup` / `AppGroup` are shared public records.** Adding `Enabled` changes record equality and anything that
  serializes them: the policy fingerprint, goldens and tests that build groups positionally. Run `impact` on both records.
  Keep the parameter optional and last, so that positional call sites keep compiling.
- **Downgrade.** An older build drops the unknown group `Enabled` field and the section keys on its next write, so after a
  downgrade every disabled group comes back on. The `AllowedApps` mirror softens this for apps only. Accepted and
  documented.
- **The `AllowedApps` mirror now follows the effective view.**
  - `RoutingSettingsTests:1372` (`AllowedApps_Slot_…`) and the Android legacy landing (`AppHost.LandLegacyAllowedApps`)
    must keep their meaning.
  - Verify that the landing does not re-migrate on a profile where everything is off: `AppGroups` is present, so it must
    not.
- **Linux app-mode session when the last active group turns off mid-session.** The watcher then sees empty routes, the same
  as emptying every group today ("on/off applies at the next connect"). No new behaviour is expected, but check it on a live
  cgroup v2 host.
- **Overlap with the macOS plan.** [`macos-app-groups`](macos-app-groups.md) edits `ConnectAppMode` and the `MacPlatform`
  provider. If it lands first, its readers must go through the active view too.
- **Header-row width at phone size.** The extra checkbox competes with fold, name, gateway, ↑/↓ and delete. Verify the
  `data-label` card layout at 400 px.
- **Manual checks (deployment time):**
  - A browser pass of the sub-tab via `npm run dev:demo` at 400 / 768 / 1280 px, dark and light: the top unmatched line,
    section and group switches, dim notes and rows, and the disabled states.
  - Live Linux / macOS / Windows: domain group and section off/on without a reconnect.
  - Linux cgroup v2 and an Android device: app group and section off → next connect.
  - An Android build with the android workload.

## Implementation Result

**Status:** completed · **Date:** 2026-10-28 · **Commit:** c724dda

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Storage + engine: section and group flags, effective application | done | `AppRulesEnabled` / `DomainRulesEnabled` top-level keys and optional `Enabled` on `ExitNodeGroup` / `AppGroup` (only `false` stored); `AppliedRules` skips off groups, Domain off → no rules (Default kept, observation only from `ObserveDns`); `ActiveAppGroups` / `ActiveTunnelApps` feed `SessionAppRoutes`, `ConnectRouteMode`, `ConnectAppsOnlyVpn`, `ConnectAppMode`; `AllowedApps` mirror = active tunnel apps; stale `ExitRulesEnabled:false` does not turn Domain rules off |
| 2 | API + CLI | done | `GET/PUT /api/routing` carry `appRulesEnabled` / `domainRulesEnabled` and `enabled` per group (400 on a wrong type, absent = keep / on); `POST /api/routing/check` skips off groups and returns `rulesOff`; `exit-rules on\|off` (+ `enable\|disable` aliases), `list` marks the section and off groups; new goldens `routing-switches.json`, `routing-bad-switch.json`, `routing-check-rules-off.json` |
| 3 | Web UI: "App rules" wording + unmatched-traffic line under the bar | done | Section, hint, toast and button wording renamed; `UnmatchedTargetLine` (`div#unmatched-target` / `#exit-default`) is the first block under the Traffic rules bar |
| 4 | Web UI: section and group switches | done | `#app-rules-enabled` / `#domain-rules-enabled`, per-group checkboxes (`group-enabled-<uid>` / `app-group-enabled-<uid>`), off notes and dimmed `tr.off` rows; all drafts behind the one Save bar; effective view in toast / next-connect / Android warning / observation count; check body sends groups + `domainRulesEnabled` |
| 5 | Knowledge base update | done | routing-settings, route-modes, exit-node-domain-routing, desktop/android/macos client docs, domain-capture, mesh-only, local-exit, index, log; troubleshooting skill FM9 line |

**Changed areas:**
- `IdNet.Client.Core`: `Storage/RoutingSettings.cs`, `Tunnel/ExitRoutingPolicy.cs`, `App/DesktopApp.cs`, `Web/Api/RoutingApi.cs`, `Cli/ExitRulesCommand.cs`, client web UI (`Web/ui/src`, `demo/`) and the regenerated `Web/static/index.html`
- Linux / Mac / Windows `Program.cs` (CLI help)
- `tests/IdNet.Tests`: routing settings, engine, web API, CLI and golden tests
- `knowledge-base/` and `.claude/skills/troubleshooting/SKILL.md`

**Verification:**
- `dotnet build tests/IdNet.Tests -p:TargetFrameworks=net10.0` and the Linux / Mac / Windows clients: 0 warnings, 0 errors.
- `dotnet test tests/IdNet.Tests`: no new failures against the 72 pre-existing ones (CRLF goldens and a few host-specific tests). Two timing tests failed once in the full run and pass on their own.
- Web `vitest run`: 355/355 (323 before the run). `npm run lint` is clean; `npm run build` has no warnings.
- Not run: the full `IdNet.slnx` build and the Droid project, because the android workload is missing on the implementing host. The Android paths were reviewed by reading.

**Manual checks remaining (deployment-time):**
- Browser pass of the Traffic rules sub-tab via `npm run dev:demo` at 400 / 768 / 1280 px, dark and light: top unmatched line, section and group switches, dim notes and rows, disabled states, header-row width at phone size.
- Live Linux / macOS / Windows Full tunnel: domain group and Domain rules off/on apply without a reconnect, and DNS observation stops when off.
- Linux cgroup v2 host and Android device: app group / App rules off → next connect.
- Android build with the android workload, plus a full `IdNet.slnx` build.
- Downgrade to an older build drops the new flags (documented, accepted).

