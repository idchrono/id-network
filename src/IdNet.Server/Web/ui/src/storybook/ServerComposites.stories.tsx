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

export const TokenGateStory: Story = {
    name: "Token gate",
    render: () => (
        <TokenGate
            product="mesh control"
            subtitle={<>Enter the admin token from <code>--web-token</code> / <code>IDNET_WEB_TOKEN</code>.</>}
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
// not one — the same override the vitest cases use shows the panel's four rows (three client + the Linux · server command
// of install-server.sh) against the very same fixture catalog the demo serves.
export const PublicDownloadsInstall: Story = {
    name: "Downloads · install commands",
    render: () => <PublicSurface><Downloads secureOverride /></PublicSurface>,
};
