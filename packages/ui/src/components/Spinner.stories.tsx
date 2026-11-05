import type { Meta, StoryObj } from "@storybook/react-vite";
import { Spinner } from "./Spinner";
import { Button } from "./Button";
import { Sample } from "../story-support";

// The running-state disc (aria-hidden): its own, and inside the primary button whose action is in
// flight — the Diagnostics "run" idiom. Stopped under prefers-reduced-motion (ui.css).
const meta = {
  title: "ui/Spinner",
  component: Spinner,
} satisfies Meta<typeof Spinner>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {
  render: () => (
    <Sample>
      <p>
        <Spinner /> checking…
      </p>
    </Sample>
  ),
};

export const InAPrimaryButton: Story = {
  render: () => (
    <Sample>
      <Button variant="primary" disabled>
        <Spinner /> running…
      </Button>
    </Sample>
  ),
};
