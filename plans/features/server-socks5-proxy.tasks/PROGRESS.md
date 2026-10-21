# Implementing: Server SOCKS5 Proxy on the Mesh IP (+ inbound source-IP anti-spoofing)

**Plan:** [server-socks5-proxy.md](../server-socks5-proxy.md) · **Started:** 2026-10-21 · **Updated:** 2026-10-21
**Baseline:** build ok (25 pre-existing warnings, 0 errors); tests 1142/1148 green on Windows host — 6 pre-existing failures (env/flaky): DesiredConnectionSupervisorTests ×2, DesktopWebApiTests.Stats_Idle_Has_The_Documented_Shape, EmbeddedExitNodeTests.Up_Path_Registers_The_Gateway_And_Probes_NAT, LogsWebApiTests.No_Params_Merges_Ring_And_Today_File_Deduping_Lines_Present_In_Both, WinNetConfigTests.Best_Route_To_The_Internet_Carries_The_Default_Gateway

## Tasks

- [x] [01 — Inbound source-IP anti-spoofing in MeshNode](01-inbound-source-policy.md) — done
- [x] [02 — Socks5Server + destination filter in IdNet.Core](02-socks5-server-core.md) — done
- [x] [03 — ProxyService + Program wiring](03-proxy-service.md) — done
- [x] [04 — REST API: GET/PUT /api/proxy](04-proxy-rest-api.md) — done
- [x] [05 — Server web UI: Proxy tab](05-proxy-web-ui.md) — done
- [x] [06 — Update knowledge-base](06-knowledge-base.md) — done

## Manual checks (not automated)

- VPS: `ss -ltnp` shows the proxy only on the overlay IP.
- `curl --socks5-hostname user:pass@<exit-ip>:1080 https://ifconfig.me` from a mesh-only Linux/Windows client returns the server egress IP.
- A non-listed device is rejected; 5 bad passwords trigger a lockout (warn line in the journal).
- Full-tunnel and LAN-access clients still work after upgrading nodes to the anti-spoofing build.
- Browser pass of the Proxy tab (save, generate, one-time connection string, device checklist).
