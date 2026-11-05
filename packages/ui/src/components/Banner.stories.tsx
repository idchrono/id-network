import type { Meta, StoryObj } from "@storybook/react-vite";
import { Banner } from "./Banner";
import { Button } from "./Button";
import { Sample } from "../story-support";

// The full-width status strip under the nav (plan #66 P5) — the client ReconnectBanner shape:
// warn-typed bar (role="status"), message left, action right, wraps when narrow. The client passes
// id="reconnect-banner" and composes the reasons; the busy state just disables the action. Check
// under both toolbar themes.
const meta = {
  title: "ui/Banner",
  component: Banner,
} satisfies Meta<typeof Banner>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {
  render: () => (
    <Sample>
      <Banner id="reconnect-banner" action={<Button id="reconnect-now" variant="primary">Reconnect</Button>}>
        settings changed — reconnect to apply (DNS, local subnets)
      </Banner>
    </Sample>
  ),
};

export const Busy: Story = {
  // the action disabled while the reconnect is in flight (the client: "reconnecting…")
  render: () => (
    <Sample>
      <Banner id="reconnect-banner" action={<Button id="reconnect-now" variant="primary" disabled>reconnecting…</Button>}>
        settings changed — reconnect to apply (routing mode)
      </Banner>
    </Sample>
  ),
};
