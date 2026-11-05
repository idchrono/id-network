import type { Meta, StoryObj } from "@storybook/react-vite";
import { AppHeader } from "./AppHeader";
import { Sample } from "../story-support";

// The app header of both SPAs (plan #66 P6): title left, #conn + #ver + #logout right. The client
// renders all three (conn always, version string, logout unless native); the server has no version
// line. Each difference is a prop — check the two host shapes and the conn kinds under both
// toolbar themes. The ☰ compact-menu portal lands inside <header> in the real apps (NavBar
// menuInto), not visible here.
const meta = {
  title: "ui/AppHeader",
  component: AppHeader,
  args: {
    product: "client",
    conn: { kind: "connected", label: "live" },
    version: "v0.9.4 · server v0.9.4",
    onLogout: () => {},
  },
} satisfies Meta<typeof AppHeader>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Client: Story = {};

export const Server: Story = {
  // the admin SPA: its product word, no version line
  args: { product: "mesh control", version: undefined },
};

export const ReconnectingNoLogout: Story = {
  // the client's native shell has no token to forget; the conn dot reads reconnecting…
  args: { onLogout: undefined, conn: { kind: "connecting", label: "reconnecting…" } },
};

export const InitialBare: Story = {
  // before the first call the client shows the bare idle disc; the server shows no indicator at all
  args: { conn: { kind: "idle" } },
  render: (args) => (
    <Sample>
      <AppHeader {...args} />
      <AppHeader {...args} conn={undefined} />
    </Sample>
  ),
};
