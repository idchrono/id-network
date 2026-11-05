import type { Meta, StoryObj } from "@storybook/react-vite";
import { AppHeader } from "./AppHeader";
import { Sample } from "../story-support";

// The app header of both SPAs (plan #66 P6): title left, #conn + #ver + #logout right. Every
// difference is a prop — omit conn for no indicator, omit version for no line, omit onLogout
// for no button — check the prop states below under both toolbar themes. The ☰ compact-menu
// portal lands inside <header> in the real apps (NavBar menuInto), not visible here.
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

export const Default: Story = {};

export const Reconnecting: Story = {
  // the native-shell state: no token to forget; the conn dot reads reconnecting…
  args: { onLogout: undefined, conn: { kind: "connecting", label: "reconnecting…" } },
};

export const Bare: Story = {
  // before the first call: the bare idle disc, and below it the header with no indicator at all
  args: { conn: { kind: "idle" } },
  render: (args) => (
    <Sample>
      <AppHeader {...args} />
      <AppHeader {...args} conn={undefined} />
    </Sample>
  ),
};
