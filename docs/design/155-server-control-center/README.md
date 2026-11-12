# Server Control Center visual check (plan #155)

Captured from the server demo at 1440×1000 and 390×844. The widths are the contract; the height follows the content
(the long Maintenance page would otherwise hide its tables). Dark theme, headless Chrome.

```bash
npm run dev:demo --workspace @idnet/server-ui -- --port 5202 --strictPort
node scripts/ui-visual-check-server.mjs
```

`UI_DEMO_URL` overrides the base URL, `CHROME` the browser binary. The admin captures seed the stored `demo` token
(the server SPA has no `?token=` boot path); the gate capture runs without it.

| Surface | Desktop | Phone | Mock reference |
|---|---|---|---|
| Overview | [overview-1440.png](overview-1440.png) | [overview-390.png](overview-390.png) | mock `overview/populated`, compare sheet below |
| Logs | [logs-1440.png](logs-1440.png) | [logs-390.png](logs-390.png) | mock `logs/default` |
| Access | [access-1440.png](access-1440.png) | [access-390.png](access-390.png) | mock `access/off` |
| Maintenance | [maintenance-1440.png](maintenance-1440.png) | [maintenance-390.png](maintenance-390.png) | mock `maintenance/populated` |
| Token gate | [gate-1440.png](gate-1440.png) | [gate-390.png](gate-390.png) | mock `gate/default` |
| Join link (live) | [join-1440.png](join-1440.png) | [join-390.png](join-390.png) | mock `join/live` |
| Join link (expired / unknown) | [join-expired-1440.png](join-expired-1440.png) · [join-unknown-1440.png](join-unknown-1440.png) | [join-expired-390.png](join-expired-390.png) · [join-unknown-390.png](join-unknown-390.png) | mock `join/expired`, `join/unknown` |
| Public downloads | [downloads-1440.png](downloads-1440.png) | [downloads-390.png](downloads-390.png) | mock `downloads/populated` |

Side-by-side mock (left) and implementation (right): [compare-overview.png](compare-overview.png),
[compare-logs.png](compare-logs.png), [compare-access.png](compare-access.png),
[compare-maintenance.png](compare-maintenance.png), [compare-gate.png](compare-gate.png),
[compare-join.png](compare-join.png), [compare-downloads.png](compare-downloads.png). The mock originals are attached
to the issue; the compare sheets are composed from them and the captures above.

## The other states are one demo switch away

The demo serves the mock's whole state matrix; the captures above are the default states.

```bash
IDNET_UI_DEMO_DEVICES=none      # empty Overview (no devices, no traffic)
IDNET_UI_DEMO_SECURITY=pending  # the QR enrolment panel; =on the enabled 2FA state
IDNET_UI_DEMO_PROXY=off|socks   # proxies stopped / SOCKS5 only
IDNET_UI_DEMO_LOGS=none         # empty console
IDNET_UI_DEMO_RELEASES=none     # nothing published (admin + public downloads)
IDNET_UI_DEMO_BACKUPS=none      # no archive
IDNET_UI_DEMO_PINNED=1          # the pinned update source
```

## Review

Every surface is composed from `@idnet/ui` primitives: `PageShell` (page column), `PageHeader`, `Panel`, `SummaryStrip`
/ `SummaryTile`, `StatTile`/`Sparkline`, `Table` (fixed widths, totals row, detail row), `SettingRow`, `Disclosure`,
`EmptyState`, `InlineNotice`, `LogConsole`, `QrCode`, `ShaCell`, `CopyButton`, `MonoBlock`, `LinkButton`. No page
stylesheet exists — `src/IdNet.Server/Web/ui/src/style.css` is deleted and the public entries carry no `<style>`; the
guard test `page-style-guard.test.ts` keeps it that way.

## Deliberate deviations

- The devices table carries four row actions (details / traffic / rename / revoke); the mock drew three. The table
  therefore needs the 1360 px page column (`PageShell` wide) — at 1280 the `revoke` button clipped.
- `revoked (n)` stays an audit disclosure under the devices table (`#clients-revoked`), not a chip in the panel head.
- The Logs toolbar row lives inside `LogConsole` (the client SPA's composition), not in a `Panel` head; the visual
  result is the mock's single row.
- The app header, tab strip and change-token control are the shared kit shell, unchanged (out of scope, as in #146).
- The mock's sample numbers (device counts, sizes, versions) are design content; the demo fixtures follow the same
  shapes but their own values.
