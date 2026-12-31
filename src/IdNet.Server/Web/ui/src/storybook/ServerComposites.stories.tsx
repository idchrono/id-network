// Server composites (plan #155): the six shipped surfaces rendered from fixture state, so the Storybook review sees the
// pages this plan built — not a second mock markup. The admin stories install the demo API (same fixtures as `dev:demo`).
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect, useMemo } from "react";
import type { ReactNode } from "react";
import { ConfirmProvider, PageShell, TokenGate } from "@idnet/ui";
import { AdminProvider } from "../store";
import OverviewPage from "../components/OverviewPage";
import LogsPage from "../components/LogsPage";
import AccessPage from "../components/AccessPage";
import MaintenancePage from "../components/MaintenancePage";
import { DeviceAddedCard } from "../components/AddDeviceFlow";
import type { AddClientResponse } from "../types";
import { Join } from "../join";
import { installDemoApi } from "./demoApi";
import type { DemoApiOptions } from "./demoApi";

const meta = { title: "Server/Composites" } satisfies Meta;
export default meta;
type Story = StoryObj<typeof meta>;

// Installs the fixture API before the provider boots and renders the page inside the same PageShell the app uses.
function AdminSurface({ children, ...opts }: { children: ReactNode } & DemoApiOptions) {
    const cleanup = useMemo(() => installDemoApi(opts), []); // eslint-disable-line react-hooks/exhaustive-deps -- one install per story mount
    useEffect(() => () => cleanup(), [cleanup]);
    return (
        <AdminProvider>
            <ConfirmProvider>
                <PageShell>{children}</PageShell>
            </ConfirmProvider>
        </AdminProvider>
    );
}

function PublicSurface({ children, ...opts }: { children: ReactNode } & DemoApiOptions) {
    const cleanup = useMemo(() => installDemoApi(opts), []); // eslint-disable-line react-hooks/exhaustive-deps
    useEffect(() => () => cleanup(), [cleanup]);
    return <>{children}</>;
}

export const Overview: Story = { render: () => <AdminSurface><OverviewPage /></AdminSurface> };
export const Logs: Story = { render: () => <AdminSurface><LogsPage /></AdminSurface> };
export const Access: Story = { render: () => <AdminSurface><AccessPage /></AdminSurface> };
// #460 — the Access tab with a pending 2FA setup: one click (Generate new QR) from here opens the setup panel whose
// copy button rides the kit copyText (execCommand fallback on plain http), so the review sees the fixed button in situ.
export const AccessSecurityPending: Story = {
    name: "Access · two-factor setup pending",
    render: () => <AdminSurface demo={{ security: "pending" }}><AccessPage /></AdminSurface>,
};
// Spec #640 — the Access tab's built-in TLS card, each from the same fixtures `dev:demo` uses (DemoApiOptions.demo ==
// the IDNET_UI_DEMO_TLS matrix), so the review sees the serving and expired-certificate states without a server.
export const AccessTlsOn: Story = {
    name: "Access · built-in TLS serving (https)",
    render: () => <AdminSurface demo={{ tls: "on" }}><AccessPage /></AdminSurface>,
};
export const AccessTlsExpired: Story = {
    name: "Access · built-in TLS certificate expired",
    render: () => <AdminSurface demo={{ tls: "expired" }}><AccessPage /></AdminSurface>,
};
export const Maintenance: Story = { render: () => <AdminSurface><MaintenancePage /></AdminSurface> };

// Spec #236 task 04 — the server-access card's special states, each from
// the same fixtures `dev:demo` uses (DemoApiOptions.demo == the IDNET_UI_DEMO_* matrix), so the review sees every state
// the task ships without booting a server.
export const OverviewBindRestart: Story = {
    name: "Overview · bind restart required",
    render: () => <AdminSurface demo={{ bind: "restart" }}><OverviewPage /></AdminSurface>,
};
export const OverviewBindFailed: Story = {
    name: "Overview · bind failed (fallback to loopback)",
    render: () => <AdminSurface demo={{ bind: "failed" }}><OverviewPage /></AdminSurface>,
};
export const OverviewTrustEnvPinned: Story = {
    name: "Overview · trust list env-pinned",
    render: () => <AdminSurface demo={{ trustProxy: "env" }}><OverviewPage /></AdminSurface>,
};
// Spec #461 — the Server updates card leads the Maintenance tab: one composite per IDNET_UI_DEMO_SERVERUPDATE state beyond
// the default "current" (the plain Maintenance story above), so the review sees the offer, the failure, the blocked
// install and the restart in the real page composition.
export const MaintenanceServerUpdateAvailable: Story = {
    name: "Maintenance · server update available",
    render: () => <AdminSurface demo={{ serverUpdate: "available" }}><MaintenancePage /></AdminSurface>,
};
export const MaintenanceServerUpdateError: Story = {
    name: "Maintenance · server update failed",
    render: () => <AdminSurface demo={{ serverUpdate: "error" }}><MaintenancePage /></AdminSurface>,
};
export const MaintenanceServerUpdateUnavailable: Story = {
    name: "Maintenance · server update not installable",
    render: () => <AdminSurface demo={{ serverUpdate: "unavailable" }}><MaintenancePage /></AdminSurface>,
};
export const MaintenanceServerUpdating: Story = {
    name: "Maintenance · server updating",
    render: () => <AdminSurface demo={{ serverUpdate: "updating" }}><MaintenancePage /></AdminSurface>,
};
// Spec #237 S4 — the temporary-files card rides the Maintenance composite in both demo states: the default renders the
// seeded debris report; this one is the clean machine where the card has nothing to reclaim.
export const MaintenanceTempNone: Story = {
    name: "Maintenance · clean machine (no debris)",
    render: () => <AdminSurface demo={{ temp: "none" }}><MaintenancePage /></AdminSurface>,
};
// Spec #412 — the backup dir unavailable state: the configured dir is gone (unmounted disk), so the Backups card
// carries the warn notice above its form while the server keeps the index and refuses writes.
export const MaintenanceBackupsUnavailable: Story = {
    name: "Maintenance · backup directory unavailable",
    render: () => <AdminSurface demo={{ backups: "unavailable" }}><MaintenancePage /></AdminSurface>,
};
// Spec #638 — the opt-in passphrase encryption state: the config's encryption block is on, so the Backups card's
// toggle renders seeded on with the create-only passphrase field below it (the field rides the create request —
// never saved), and the seeded archives carry the sealed .tar.gz.idnetenc shape.
export const MaintenanceBackupsEncrypted: Story = {
    name: "Maintenance · backups encrypted",
    render: () => <AdminSurface demo={{ backups: "encrypted" }}><MaintenancePage /></AdminSurface>,
};
// Spec #334 — the built-in exit role on the dashboard's Mesh access card. The default story is the approved, NAT-installed
// "on" state; these two are the fresh install (claim advertised, `server` record unapproved) and the approved-but-broken
// NAT setup whose reason the card folds in.
export const OverviewExitPending: Story = {
    name: "Overview · exit awaiting gateway approval",
    render: () => <AdminSurface demo={{ exit: "pending" }}><OverviewPage /></AdminSurface>,
};
export const OverviewExitDegraded: Story = {
    name: "Overview · exit NAT degraded",
    render: () => <AdminSurface demo={{ exit: "degraded" }}><OverviewPage /></AdminSurface>,
};

// #457: the expired "device added" card's two faces. The plain card keeps plan #82's regenerate CTA; the
// replacement card (the Devices row's confirmed path, #197) points at the row instead — its device is joined,
// so the bodyless re-issue its button would post is refused 409 every time.
const EXPIRED_LINK: AddClientResponse = {
    client: { clientId: "c001", name: "phone", online: false },
    joinLink: "http://10.0.0.9:8787/join/Ab12Cd34Ef56Gh78Ij90Kl12Mn34Op56",
    joinExpiresAtUtc: new Date(Date.now() - 60_000).toISOString(), // born expired — the countdown never runs
};
export const DevicesExpiredLinkCard: Story = {
    name: "Devices · expired link card",
    render: () => <AdminSurface><DeviceAddedCard resp={EXPIRED_LINK} /></AdminSurface>,
};
export const DevicesExpiredReplacementCard: Story = {
    name: "Devices · expired replacement card",
    render: () => <AdminSurface><DeviceAddedCard resp={EXPIRED_LINK} replaced /></AdminSurface>,
};

export const TokenGateStory: Story = {
    name: "Token gate",
    render: () => (
        <TokenGate
            product="mesh control"
            subtitle={<>Enter the admin token from env <code>IDNET_WEB_TOKEN</code>, or from the <code>web-token</code> file in the server&apos;s data directory.</>}
            tokenPlaceholder="admin token"
            error=""
            hidden={false}
            onSubmit={() => undefined}
        />
    ),
};

export const JoinLive: Story = {
    name: "Join · live",
    render: () => <PublicSurface join="live"><Join /></PublicSurface>,
};

export const JoinExpired: Story = {
    name: "Join · expired",
    render: () => <PublicSurface join="expired"><Join /></PublicSurface>,
};
