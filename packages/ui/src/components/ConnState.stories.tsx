import type { Meta, StoryObj } from "@storybook/react-vite";
import { ConnState } from "./ConnState";
import { Sample } from "../story-support";

// The connection-state indicator: the client hero dot (`hero-dot ${kind}` → `kind` prop) and both
// apps' #conn. Bare = decorative disc + title; with a label it is the header indicator — the
// server maps live→connected ("live") and reconnecting→connecting ("reconnecting"). Check all four
// kinds bare and labelled under both toolbar themes.
const meta = {
  title: "ui/ConnState",
  component: ConnState,
} satisfies Meta<typeof ConnState>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Kinds: Story = {
  render: () => (
    <Sample>
      <p>
        <ConnState kind="connected" /> connected · <ConnState kind="connecting" /> connecting ·{" "}
        <ConnState kind="error" /> error · <ConnState kind="idle" /> idle
      </p>
    </Sample>
  ),
};

export const HeaderIndicator: Story = {
  // #conn in the header: label inherits the kind's colour (.conn.ok accent / .conn.bad warn for free)
  render: () => (
    <Sample>
      <header style={{ width: "max-content" }}>
        <h1>id</h1>
        <span className="header-right">
          <ConnState id="conn" kind="connected">
            live
          </ConnState>
          <ConnState kind="connecting">
            reconnecting
          </ConnState>
          <ConnState kind="idle" />
        </span>
      </header>
    </Sample>
  ),
};
