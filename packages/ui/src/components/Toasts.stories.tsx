import type { Meta, StoryObj } from "@storybook/react-vite";
import { Button } from "./Button";
import { Toasts, useToasts, type ToastItem } from "./Toasts";
import { Sample } from "../story-support";

// The #toasts corner stack for both apps (plan #66 P5, AC2): info toasts auto-hide after 4.2 s,
// an identical repeat folds into the visible toast as ×N (and restarts its timer) instead of
// stacking, error toasts stay until their × is clicked, the stack is aria-live. The static stories
// are the render states; `Live` runs the real hook. Check under both toolbar themes.
const meta = {
  title: "ui/Toasts",
  component: Toasts,
} satisfies Meta<typeof Toasts>;

export default meta;
type Story = StoryObj<typeof meta>;

const noop = () => {};

const stack = (toasts: ToastItem[], onDismiss = noop) => (
  <Sample>
    <p className="dim">the real stack pins bottom-right of the viewport — this is its render state.</p>
    <Toasts toasts={toasts} onDismiss={onDismiss} />
  </Sample>
);

export const Info: Story = {
  render: () => stack([{ id: 1, msg: "settings saved", isErr: false, count: 1 }]),
};

export const Folded: Story = {
  // the same message twice+ folds into one toast with a ×N counter (mono, dim)
  render: () => stack([{ id: 1, msg: "copied to clipboard", isErr: false, count: 4 }]),
};

export const StickyError: Story = {
  // errors carry the --err border and the × close — they never auto-hide, a failure can't scroll by unread
  render: () => stack([{ id: 1, msg: "revoke failed: device not found", isErr: true, count: 1 }]),
};

export const Live: Story = {
  // the real useToasts hook: 4.2 s auto-hide, repeats folding (press twice fast — one toast, ×2),
  // sticky errors with a working × dismiss; open the a11y panel — the #toasts div is aria-live
  render: function LiveDemo() {
    const { toasts, toast, dismiss } = useToasts();
    return (
      <Sample>
        <div className="btns">
          <Button variant="primary" onClick={() => toast("settings saved")}>
            info (4.2 s auto-hide)
          </Button>
          <Button onClick={() => toast("copied to clipboard")}>repeat info (folds ×N)</Button>
          <Button variant="danger" onClick={() => toast("revoke failed: device not found", true)}>
            error (sticky, × closes)
          </Button>
        </div>
        <p className="dim">
          click “repeat info” twice: one toast, counter ×2, its timer restarted; the error outlives every
          info toast until dismissed.
        </p>
        <Toasts toasts={toasts} onDismiss={dismiss} />
      </Sample>
    );
  },
};
