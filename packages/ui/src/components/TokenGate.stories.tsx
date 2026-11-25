import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { Button } from "./Button";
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

// The server keeps the gate mounted and only hides it while signed in (spec #321 item 15): sign in with any token (and a 6-digit
// code), then "change token" plays the logout — the gate is revealed again with BOTH fields empty, never with the previous
// credential waiting for one click on "Sign in".
function SignInOut(args: Parameters<typeof TokenGate>[0]) {
  const [signedIn, setSignedIn] = useState(false);
  return (
    <Sample>
      <TokenGate {...args} hidden={signedIn} onSubmit={() => setSignedIn(true)} />
      {signedIn && (
        <Button id="logout" variant="ghost" onClick={() => setSignedIn(false)}>
          change token
        </Button>
      )}
    </Sample>
  );
}

export const RevealedAfterLogout: Story = {
  name: "Revealed after logout",
  args: { product: "mesh control", tokenPlaceholder: "admin token", requireCode: true },
  render: (args) => <SignInOut {...args} />,
};
