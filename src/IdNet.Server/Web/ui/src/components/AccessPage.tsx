// The Access tab (plan #120, recomposed in plan #155, trimmed in spec #252, proxy section removed in #291): the
// "who can reach the server, and with what credential" settings. 2FA leads because it is the step to take before
// exposing the web admin; the built-in TLS card (spec #640) sits beside it — the optional https the admin serves with
// the operator's own certificate, the alternative to the reverse proxy of guides/web-admin-public-exposure.md. The
// page owns the PageHeader and the live state strip; the children own their Panels and report their status up so the
// strip can answer at a glance.
import { useState } from "react";
import { PageHeader, Stack, SummaryStrip, SummaryTile } from "@idnet/ui";
import type { SecurityStatus } from "../api";
import SecurityPage from "./SecurityPage";
import TlsCard from "./TlsCard";

export default function AccessPage() {
    const [security, setSecurity] = useState<SecurityStatus | null>(null);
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
                </SummaryStrip>

                <SecurityPage onStatus={setSecurity} />
                <TlsCard />
            </Stack>
        </section>
    );
}
