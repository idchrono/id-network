import type { Meta, StoryObj } from "@storybook/react-vite";
import { TokenGate } from "./TokenGate";
import { Sample } from "../story-support";

// The token gate of both SPAs (plan #66 P6): the card asking for the per-run token. Every
// difference is a prop — the `subtitle`/`tokenPlaceholder` copy, the optional TOTP code slot
// (`requireCode`) and the host's verbatim `error` line. Enter submits the form (implicit
// submission). The submit button reads "Sign in" in both SPAs — the gate authenticates, it
// connects nothing (plan #74 glossary sweep; it used to say "Connect"). Check the prop states
// below under both toolbar themes.
const meta = {
  title: "ui/TokenGate",
  component: TokenGate,
  args: {
    product: "client",
    subtitle: "Enter the token printed at startup.",
    error: "",
    onSubmit: () => {},
  },
} satisfies Meta<typeof TokenGate>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {
  render: (args) => (
    <Sample>
      <TokenGate {...args} />
    </Sample>
  ),
};

export const WithCode: Story = {
  // the TOTP second factor (plan server-web-2fa-totp): the 6-digit code field beside the token;
  // tokenPlaceholder carries the host's own copy
  args: { tokenPlaceholder: "admin token", requireCode: true },
  render: (args) => (
    <Sample>
      <TokenGate {...args} />
    </Sample>
  ),
};

export const Rejected: Story = {
  // error line verbatim from the host, height reserved while empty
  args: { error: "token rejected — enter a valid token" },
  render: (args) => (
    <Sample>
      <TokenGate {...args} />
    </Sample>
  ),
};
