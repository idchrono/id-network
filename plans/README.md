# IdNet Plans

## Rules

- An item (feature / task / bug) lives in `plans/<kind>/` while it is open and is listed in the matching table below.
- When an item is done:
  1. Mark it in its file: `## Status: Completed (<date> — <commit/PR>)`.
  2. Move the file to `plans/archive/<kind>/` with `git mv` (so history keeps the rename, not delete+add).
  3. Remove the item from its table below and add a row to the Archive table.
- Archived files are frozen — no further edits except history corrections.

## Features

| Name | Description | Blockers |
|------|-------------|----------|
| [macOS: traffic-rule app groups (own exit node + "this device")](features/macos-app-groups.md) | App groups on macOS via socket-owner lookup (pcblist → pid → bundle id / path) feeding `AppFlowGatewayResolver`, and "this device" via a user-space relay in app mode (TCP fed by pf `route-to lo0` + `rdr`; UDP / ICMP echo relayed by the daemon). | Phase 1 verified on macOS 26; the reflection spike FAILED and phase 2 was re-planned to the rdr→lo0 relay; relay code landed 2026-10-29 (shipped disabled); the relay spike on a macOS 26 host gates the flip; real `pcblist_n` fixtures, Safari/WebKit attribution and an android-workload build remain |

## Tasks

| Name | Description | Blockers |
|------|-------------|----------|
_None open._

## Bugs

| Item | Description | Blockers |
|------|-------------|----------|
| [Android: JNI SIGABRT in WebView request interceptor](bugs/android-webview-interceptor-jni-sigabrt.md) | Native abort from stale/deleted JNI Global in `MainActivity_Interceptor.n_shouldInterceptRequest`; kills the shell and its tunnel; reproduced ×4 incl. idle plain-UI churn. | **Shipping blocker** for the Android release; upstream Mono-bridge corroboration not yet confirmed (search tooling blocked this session) |

## Archive

| Item | Kind | Completed |
|------|------|-----------|
_None — archived plans were purged on 2026-10-31; they remain in git history (last tree: a120a62)._
