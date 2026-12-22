// The Server updates card (spec #461) as its own Storybook primitive: every IDNET_UI_DEMO_SERVERUPDATE state rendered from
// the same fixtures the dev demo serves (demo/fixtures.ts demoServerUpdate), inside the admin provider + confirm host the
// page uses. The Maintenance composites (Server/Composites) render it in the page composition.
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect, useMemo } from "react";
import { ConfirmProvider, PageShell } from "@idnet/ui";
import { AdminProvider } from "../store";
import ServerUpdatePanel from "../components/ServerUpdatePanel";
import type { DemoOptions } from "../../demo/fixtures";
import { installDemoApi } from "./demoApi";

const meta = { title: "Server/ServerUpdatePanel" } satisfies Meta;
export default meta;
type Story = StoryObj<typeof meta>;

function Surface({ state }: { state: NonNullable<DemoOptions["serverUpdate"]> }) {
    const cleanup = useMemo(() => installDemoApi({ demo: { serverUpdate: state } }), [state]);
    useEffect(() => () => cleanup(), [cleanup]);
    return (
        <AdminProvider>
            <ConfirmProvider>
                <PageShell>
                    <ServerUpdatePanel />
                </PageShell>
            </ConfirmProvider>
        </AdminProvider>
    );
}

export const Current: Story = { name: "up to date", render: () => <Surface state="current" /> };
export const Available: Story = { name: "update available", render: () => <Surface state="available" /> };
export const Failed: Story = { name: "install failed", render: () => <Surface state="error" /> };
export const Unavailable: Story = { name: "not installable (idnet unit)", render: () => <Surface state="unavailable" /> };
export const Updating: Story = { name: "updating", render: () => <Surface state="updating" /> };
