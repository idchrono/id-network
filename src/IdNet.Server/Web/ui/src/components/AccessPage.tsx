// The Access tab (plan #120, recomposed in plan #155): two-factor authentication FIRST, then the SOCKS5/HTTP proxies —
// the two "who can reach the server, and with what credential" settings on one page. 2FA leads because it is the step to
// take before exposing the web admin over HTTPS (guides/web-admin-public-exposure.md) — which is exactly what the
// spec #233 TLS card below does, so it sits last: the credential first, the exposure after it. The page owns the
// PageHeader and the live state strip; the children own their Panels and report their status up so the strip can
// answer at a glance.
import { useState } from "react";
import { PageHeader, Stack, SummaryStrip, SummaryTile } from "@idnet/ui";
import type { SecurityStatus } from "../api";
import type { ProxySettings, TlsStatus } from "../types";
import SecurityPage from "./SecurityPage";
import ProxyPage from "./ProxyPage";
import TlsCard from "./TlsCard";

export default function AccessPage() {
    const [security, setSecurity] = useState<SecurityStatus | null>(null);
    const [proxy, setProxy] = useState<ProxySettings | null>(null);
    const [tls, setTls] = useState<TlsStatus | null>(null);
    const socks = proxy?.status.listeners.find((l) => l.protocol === "socks5");
    const http = proxy?.status.listeners.find((l) => l.protocol === "http");
    const twoFactor = security === null ? "…" : security.enabled ? "on" : security.hasPendingSetup ? "pending" : "off";
    return (
        <section id="page-access">
            <Stack gap="md">
                <PageHeader title="access" subtitle="who can reach this server, and with what credential" />

                <SummaryStrip>
                    <SummaryTile
                        id="access-2fa"
                        label="two-factor"
                        value={twoFactor}
                        tone={security?.enabled ? "accent" : "warn"}
                        detail={security?.enabled ? "token + authenticator code" : security?.hasPendingSetup ? "setup issued, not confirmed" : "admin token alone"}
                    />
                    <SummaryTile
                        id="access-socks"
                        label="socks5 proxy"
                        value={proxy === null ? "…" : proxy.enabled ? `on :${proxy.port}` : "off"}
                        tone={proxy?.enabled ? "accent" : "neutral"}
                        detail={socks ? `${socks.activeConnections} active connections` : "not listening"}
                    />
                    <SummaryTile
                        id="access-http"
                        label="http proxy"
                        value={proxy === null ? "…" : proxy.httpEnabled ? `on :${proxy.httpPort}` : "off"}
                        tone={proxy?.httpEnabled ? "accent" : "neutral"}
                        detail={http ? `${http.activeConnections} active connections` : "not listening"}
                    />
                    <SummaryTile
                        id="access-credential"
                        label="proxy credential"
                        value={proxy === null ? "…" : proxy.hasPassword ? "set" : "none"}
                        tone={proxy !== null && !proxy.hasPassword ? "warn" : "neutral"}
                        detail="one user for both listeners"
                    />
                    <SummaryTile
                        id="access-tls"
                        label="https"
                        value={tls === null ? "…" : tls.pinnedByFlag ? "pinned" : tls.state}
                        tone={tls?.state === "issued" ? "accent" : tls?.state === "error" ? "err" : tls?.state === "issuing" ? "warn" : "neutral"}
                        detail={tls?.domain ? `https://${tls.domain}/` : "not exposed publicly"}
                    />
                </SummaryStrip>

                <SecurityPage onStatus={setSecurity} />
                <ProxyPage onStatus={setProxy} />
                <TlsCard onStatus={setTls} />
            </Stack>
        </section>
    );
}
