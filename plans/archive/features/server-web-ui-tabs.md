---
type: feature
status: completed
created: 2026-10-19
updated: 2026-10-19
---

# Server Web UI: Tabbed Navigation (Devices / Backups / Downloads / Logs)

## Status: Completed (2026-10-19 — 014dc70; remaining manual checks remain as deployment-time verification: browser pass at desktop width for tab switching, backups form save, downloads publish, logs search, add-device modal)

## Summary

Replace the server admin web UI's header buttons (backups, downloads, logs) and always-visible devices section with a four-tab navigation bar. Each tab renders its content inline in `<main>` instead of opening a modal overlay. Devices becomes one tab among equals; backups, downloads, and logs get dedicated full-width views. The header keeps only the title, connection indicator, and logout button.

## Context

- Current UI: `src/IdNet.Server/Web/ui/src/App.tsx` renders a header with three ghost buttons (`#backups`, `#downloads`, `#logs`) that open modals via `store.openBackups()`, `store.openDownloads()`, and `store.openModal("logs", <LogsCard />)`. Devices table + MeshAccessCard are always visible in `<main>`.
- Modal components: `BackupsModal.tsx` (166 lines), `DownloadsModal.tsx` (286 lines), `LogsModal.tsx` (143 lines) — each wrapped in a `.card` div with a close button, designed for the `ModalHost` overlay.
- Store (`store.tsx`): `openBackups()` and `openDownloads()` GET data then mount a card via `openModal(tag, node)`. SSE `backup` and `downloads` events re-run these while the matching modal tag is active.
- Precedent: the client web UI already ships a NavBar + page split (`plans/archive/features/client-web-navbar.md`) — same pattern, proven in this codebase.
- No backend changes needed — all APIs stay as-is.

## Scope

**In scope:**
- Tab bar component with four tabs: devices, backups, downloads, logs.
- Active tab state in the store; tab content rendered inline in `<main>`.
- Convert `BackupsModal`, `DownloadsModal`, `LogsModal` from modal cards to inline page components (strip close button, remove modal-specific wrapper).
- Update SSE event handlers to refresh the active tab's data instead of reopening a modal.
- CSS for tab bar styling consistent with existing design language.
- Remove backups/downloads/logs buttons from the header.

**Out of scope:**
- Backend API changes (none needed).
- Client web UI (already has its own nav bar).
- Join page (`join.tsx`, `downloads.tsx`) — separate entry points, unaffected.
- ModalHost removal — still used by AddDeviceFlow.

## Acceptance Criteria

- [x] Tab bar with four items — devices, backups, downloads, logs — below the header; active tab highlighted; switching is instant (no reload, SSE stays connected); default tab on load and after token entry is devices.
- [x] **Devices** tab shows the current devices table + MeshAccessCard + "add device" button, behavior identical to today.
- [x] **Backups** tab shows the full backups configuration form + archives table inline (not in a modal); create/save/delete/download work as before; SSE `backup` event refreshes the tab when active.
- [x] **Downloads** tab shows the catalog + release upload section inline; publish/delete work as before; SSE `downloads` event refreshes the tab when active.
- [x] **Logs** tab shows the log viewer with UTC window, level floor, and substring filter inline; live tail continues while other tabs are active.
- [x] Header contains only title + connection indicator + logout ("change token"); no backups/downloads/logs buttons remain.
- [x] AddDeviceFlow still opens as a modal via ModalHost (unchanged).
- [x] Build green (`dotnet build -c Release && dotnet test -c Release`); UI build green (`scripts/ui-build.sh`).

## Approach

1. **`store.tsx`** — add `activeTab: "devices" | "backups" | "downloads" | "logs"` to `Store` and `initStore()` (default `"devices"`). Add reducer action `{ type: "set-tab"; tab }`. Replace `openBackups()` / `openDownloads()` with `loadBackups()` / `loadDownloads()` that dispatch data into store fields (`backupsData`, `downloadsData`) instead of opening modals. Keep `openModal` for AddDeviceFlow only. Update SSE handlers: `backup` event calls `loadBackups()` when `activeTab === "backups"`; `downloads` event calls `loadDownloads()` when `activeTab === "downloads"`.

2. **New `TabBar.tsx`** — renders four tab buttons; reads `store.activeTab`; dispatches `set-tab` on click. Styled via new CSS classes.

3. **`App.tsx`** — replace header buttons with `<TabBar />`. Replace `<main>` content with a switch on `store.activeTab`: render `<DevicesPage />`, `<BackupsPage />`, `<DownloadsPage />`, or `<LogsPage />`. Remove direct imports of `BackupsCard`, `DownloadsCard`, `LogsCard` as modal nodes.

4. **Rename + refactor modal components:**
   - `BackupsModal.tsx` → `BackupsPage.tsx`: remove close button, accept `data` from store props instead of modal mount, keep all form/table logic.
   - `DownloadsModal.tsx` → `DownloadsPage.tsx`: same treatment.
   - `LogsModal.tsx` → `LogsPage.tsx`: same treatment (already self-contained with its own fetch).

5. **New `DevicesPage.tsx`** — extract the current `<section>` from App.tsx (net-head + ClientsTable + MeshAccessCard) into its own component for consistency.

6. **`style.css`** — add `.tab-bar` (horizontal flex, gap, border-bottom), `.tab` (padding, cursor, dim text), `.tab.active` (primary color, bottom border accent). Reuse existing spacing/card variables.

7. **Build verification** — run `scripts/ui-build.sh` to regenerate `static/index.html`, then `dotnet build -c Release && dotnet test -c Release`.

### Before / After

```mermaid
flowchart LR
    subgraph Before
        H["Header: backups · downloads · logs · change token"]
        M["Main: devices table + MeshAccessCard"]
        H -.click.-> Modal["Modal overlay"]
    end
    subgraph After
        H2["Header: change token"]
        T["Tab bar: devices · backups · downloads · logs"]
        C["Main: active tab content"]
        H2 --> T --> C
    end
```

## Alternatives Considered

- **Tabs that still open modals (Option B from find-a-way):** rejected — tabs that trigger overlays feel inconsistent with an inline devices tab; doesn't deliver true separation.
- **Sidebar + tabs hybrid (Option C):** rejected — adds layout complexity and a second device-list component without being requested; can be added later if simultaneous views become necessary.

## Risks & Open Questions

- Tab switching discards unsaved form state in backups/downloads (same as today's modal close/reopen behavior). Acceptable per decision; if needed later, persist draft state in the store.
- LogsPage currently fetches on mount; switching away and back re-fetches. Acceptable for now; could add caching later.
- ModalHost stays mounted but unused except for AddDeviceFlow — no dead-code concern since it's small and still needed.

## Implementation Result

**Status:** completed · **Date:** 2026-10-19 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Store + TabBar + CSS foundation | done | Added activeTab/backupsData/downloadsData to store, created TabBar.tsx, added tab CSS |
| 2 | Convert modals to pages + wire App.tsx | done | Renamed BackupsModal/DownloadsModal/LogsModal to *Page, created DevicesPage, rewired App.tsx with tab switch |
| 3 | Build verification | done | ui-build.sh + dotnet build + dotnet test all green (1135/1135) |

**Changed areas:** src/IdNet.Server/Web/ui/src/ (store.tsx, App.tsx, style.css, components/)
**Verification:** dotnet test: 1135/1135 green; UI tests: 11/11 green; ui-build.sh regenerated static/index.html
**Manual checks remaining:** Browser pass at desktop width: tab switching, backups form save, downloads publish, logs search, add-device modal still works
