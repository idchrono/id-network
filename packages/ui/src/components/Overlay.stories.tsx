import type { Meta, StoryObj } from "@storybook/react-vite";
import { Button } from "./Button";
import { Overlay } from "./Overlay";

// The full-viewport blocking overlay (plan #66 P5) — the client self-update restart overlay shape:
// backdrop over everything (z 60, modals included), centred card, role="alert" + aria-live so the
// message is announced. Apps pass the id (#restart-overlay) and own the stale-timer that swaps the
// message for the fallback below. Check under both toolbar themes.
const meta = {
  title: "ui/Overlay",
  component: Overlay,
} satisfies Meta<typeof Overlay>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Restarting: Story = {
  // the waiting state: version text only (the client: "restarting into v2.0…")
  render: () => (
    <Overlay id="restart-overlay">
      <p>restarting into v2.0…</p>
    </Overlay>
  ),
};

export const StaleFallback: Story = {
  // after the app's fallback timer: the text changes and a centred .btns dismiss appears
  render: () => (
    <Overlay id="restart-overlay">
      <p>still restarting — reload the page if this persists</p>
      <div className="btns">
        <Button variant="ghost" id="restart-dismiss">
          dismiss
        </Button>
      </div>
    </Overlay>
  ),
};
