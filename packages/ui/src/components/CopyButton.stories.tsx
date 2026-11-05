import type { Meta, StoryObj } from "@storybook/react-vite";
import { CopyButton } from "./CopyButton";
import { Sample } from "../story-support";

// The ghost copy button with the 1500 ms "copied" flip (the mesh-card / join-page idiom). Clipboard
// writes from the Storybook iframe may be blocked — the fallback + the flip still run, so the two
// labels are reviewable either way.
const meta = {
  title: "ui/CopyButton",
  component: CopyButton,
} satisfies Meta<typeof CopyButton>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {
  render: () => (
    <Sample>
      <span className="mono">10.64.0.7</span> <CopyButton text="10.64.0.7" />
    </Sample>
  ),
};

export const CustomLabels: Story = {
  // the join page: its own idle/copied words
  render: () => (
    <Sample>
      <CopyButton text="https://example.invalid/join/token" copiedLabel="copied">
        Copy link
      </CopyButton>
    </Sample>
  ),
};

export const InAParagraph: Story = {
  // the hero line: `ghost small` twin of the overlay-IP copy button
  render: () => (
    <Sample card>
      <p>
        <span className="dim">overlay IP</span> <b className="mono">10.64.0.7</b>{" "}
        <CopyButton className="small" text="10.64.0.7">
          copy
        </CopyButton>
      </p>
    </Sample>
  ),
};
