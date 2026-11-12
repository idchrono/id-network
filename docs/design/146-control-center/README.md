# Control Center visual check (plan #146)

Captured from the client demo (`?token=demo`) at 1440×1000 and 390×844. Regenerate with:

```bash
npm run dev:demo --workspace @idnet/client-ui -- --port 5201 --strictPort
node scripts/ui-visual-check.mjs
```

`UI_DEMO_URL` overrides the base URL; `CHROME` overrides the browser binary.

| View | Desktop | Phone | Mock reference |
|---|---|---|---|
| Connection | [connection-1440.png](connection-1440.png) | [connection-390.png](connection-390.png) | #146 attachment “Mock Connection” / “Mock mobile” |
| Profiles | [profiles-1440.png](profiles-1440.png) | [profiles-390.png](profiles-390.png) | #146 attachment “Profiles mock” |
| DNS | [dns-1440.png](dns-1440.png) | [dns-390.png](dns-390.png) | #146 attachment “DNS mock” |
| Traffic | [routing-1440.png](routing-1440.png) | [routing-390.png](routing-390.png) | #146 attachment “Traffic mock” |
| Devices | [firewall-1440.png](firewall-1440.png) | [firewall-390.png](firewall-390.png) | #146 attachment “Devices mock” |
| Diagnostics | [diagnostics-1440.png](diagnostics-1440.png) | [diagnostics-390.png](diagnostics-390.png) | #146 attachment “Diagnostics mock” |

## Review

Connection follows the mock's hierarchy: large state, profile/server lines, top-right primary action, four metric tiles, chart/legend, route chain and diagnostics utility; Connection settings use segmented Routing mode/Transport, an Exit node row, apply semantics and the machine-wide footer; Profile/DNS/Updates sit on the right. Profiles/DNS use the mock card/page geometry; Traffic has the page head, four-cell policy strip, sub-tabs and Local subnets; Devices keeps the paired page-head CTAs and two-column peer/rules layout; Diagnostics keeps the existing checklist and will show the layer cards once a report exists.

## Deliberate deviations

- The app header and the `change token` button are unchanged (explicitly out of scope for #146).
- Traffic's rule groups still use the existing table-based editors under the new page head/policy strip; they are not a line-for-line copy of the mock's div-based group rows.
- Devices keeps its existing table markup under the mock's page-head/two-column layout.
- Diagnostics is captured in its empty state (the demo has no report); the checklist/layer/statistics markup is the existing one, now under the control-center styles.
- Exact font rendering and OS scrollbars are not part of the check; layout, hierarchy, controls and responsive order are.
