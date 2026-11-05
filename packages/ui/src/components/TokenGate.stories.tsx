import type { Meta, StoryObj } from "@storybook/react-vite";
import { TokenGate } from "./TokenGate";
import { Sample } from "../story-support";

// The token gate of both SPAs (plan #66 P6): the card asking for the per-run token. The client
// variant (plain subtitle, "token" placeholder) and the server's admin variant with the TOTP code
// slot (requireCode) — Enter submits the form (implicit submission), the error line carries the
// host's verbatim message. Check both variants and the error state under both toolbar themes.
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

export const Client: Story = {
  render: (args) => (
    <Sample>
      <TokenGate {...args} />
    </Sample>
  ),
};

export const ServerAdmin: Story = {
  args: {
    product: "mesh control",
    subtitle: (
      <>
        Enter the admin token printed by <code>idnet-server --web</code>.
      </>
    ),
    tokenPlaceholder: "admin token",
  },
  render: (args) => (
    <Sample>
      <TokenGate {...args} />
    </Sample>
  ),
};

export const ServerTotp: Story = {
  // the second factor (plan server-web-2fa-totp): the 6-digit code field beside the token
  args: {
    product: "mesh control",
    subtitle: (
      <>
        Enter the admin token printed by <code>idnet-server --web</code>.
      </>
    ),
    tokenPlaceholder: "admin token",
    requireCode: true,
  },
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
