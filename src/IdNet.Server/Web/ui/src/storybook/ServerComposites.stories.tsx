// Server composites (plan #155): the seven shipped surfaces rendered from fixture state, so the Storybook review sees the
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
import { Join } from "../join";
import { Downloads } from "../downloads";
import { installDemoApi } from "./demoApi";
import type { DemoApiOptions } from "./demoApi";

const meta = { title: "Server/Composites" } satisfies Meta;
export default meta;
type Story = StoryObj<typeof meta>;

// Installs the fixture API before the provider boots and renders the page inside the same PageShell the app uses.
function AdminSurface({ children, ...opts }: { children: ReactNode } & DemoApiOptions) {
    const cleanup = useMemo(() => installDemoApi(opts), []); // eslint-disable-line react-hooks/exhaustive-deps — one install per story mount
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
export const Maintenance: Story = { render: () => <AdminSurface><MaintenancePage /></AdminSurface> };

// Spec #236 task 04 — the server-access card's special states and the downloads endpoint switch's off state, each from
// the same fixtures `dev:demo` uses (DemoApiOptions.demo == the IDNET_UI_DEMO_* matrix), so the review sees every state
// the task ships without booting a server.
export const OverviewBindRestart: Story = {
    name: "Overview · bind restart required",
    render: () => <AdminSurface demo={{ bind: "restart" }}><OverviewPage /></AdminSurface>,
};
export const OverviewTrustEnvPinned: Story = {
    name: "Overview · trust list env-pinned",
    render: () => <AdminSurface demo={{ trustProxy: "env" }}><OverviewPage /></AdminSurface>,
};
export const MaintenanceDownloadsOff: Story = {
    name: "Maintenance · downloads off",
    render: () => <AdminSurface demo={{ downloads: "off" }}><MaintenancePage /></AdminSurface>,
};
// Spec #237 S4 — the temporary-files card rides the Maintenance composite in both demo states: the default renders the
// seeded debris report; this one is the clean machine where the card has nothing to reclaim.
export const MaintenanceTempNone: Story = {
    name: "Maintenance · clean machine (no debris)",
    render: () => <AdminSurface demo={{ temp: "none" }}><MaintenancePage /></AdminSurface>,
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

export const PublicDownloads: Story = {
    name: "Downloads · catalog",
    render: () => <PublicSurface><Downloads /></PublicSurface>,
};

// Spec #234: the install panel renders its copyable commands only in a secure context, and Storybook on http://localhost is
// not one — the same override the vitest cases use shows the panel's five rows (three client + the Linux · server command
// of install-server.sh + the OpenWrt · arm64 / x64 · root shell command of install-openwrt.sh, spec #380) against the very
// same fixture catalog the demo serves.
export const PublicDownloadsInstall: Story = {
    name: "Downloads · install commands",
    render: () => <PublicSurface><Downloads secureOverride /></PublicSurface>,
};
