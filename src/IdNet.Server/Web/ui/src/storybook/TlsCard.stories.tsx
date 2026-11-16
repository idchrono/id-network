// The TLS card of the Access page (spec #233) as its own review surface: every state rendered from the same fixtures
// the demo serves, so the card is reviewed without scrolling the whole Access composite. Each story installs the
// fixture API with its IDNET_UI_DEMO_TLS state; saves/renews inside a story hit the same live merge the dev demo does.
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect, useMemo } from "react";
import type { ReactNode } from "react";
import { ConfirmProvider, Stack } from "@idnet/ui";
import { AdminProvider } from "../store";
import TlsCard from "../components/TlsCard";
import { installDemoApi } from "./demoApi";
import type { DemoApiOptions } from "./demoApi";

const meta = { title: "Server/TLS card" } satisfies Meta;
export default meta;
type Story = StoryObj<typeof meta>;

function CardSurface({ children, ...opts }: { children: ReactNode } & DemoApiOptions) {
    const cleanup = useMemo(() => installDemoApi(opts), []); // eslint-disable-line react-hooks/exhaustive-deps — one install per story mount
    useEffect(() => () => cleanup(), [cleanup]);
    return (
        <AdminProvider>
            <ConfirmProvider>
                <Stack gap="md">{children}</Stack>
            </ConfirmProvider>
        </AdminProvider>
    );
}

export const Issued: Story = {
    render: () => (
        <CardSurface tls="issued">
            <TlsCard />
        </CardSurface>
    ),
};

export const Off: Story = {
    render: () => (
        <CardSurface tls="off">
            <TlsCard />
        </CardSurface>
    ),
};

export const Issuing: Story = {
    render: () => (
        <CardSurface tls="issuing">
            <TlsCard />
        </CardSurface>
    ),
};

export const Error: Story = {
    render: () => (
        <CardSurface tls="error">
            <TlsCard />
        </CardSurface>
    ),
};

export const Pinned: Story = {
    render: () => (
        <CardSurface tls="pinned">
            <TlsCard />
        </CardSurface>
    ),
};
