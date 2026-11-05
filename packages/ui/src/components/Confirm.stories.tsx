import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { Button } from "./Button";
import { ConfirmProvider, useConfirm, type ConfirmOptions } from "./Confirm";
import { Sample } from "../story-support";

// The promise-based confirm replacing window.confirm() (plan #66 P5): `await ask(opts)` on the kit
// Modal — true on the confirm button, false on cancel / Escape / backdrop. A destructive ask
// (danger) shows the red confirm button and starts focus on CANCEL. Check both under both themes.
const meta = {
  title: "ui/Confirm",
  component: ConfirmProvider,
} satisfies Meta<typeof ConfirmProvider>;

export default meta;
type Story = StoryObj<typeof meta>;

function AskDemo({ label, opts }: { label: string; opts: ConfirmOptions }) {
  const ask = useConfirm();
  const [answer, setAnswer] = useState("—");
  return (
    <Sample>
      <Button
        id="ask"
        variant="primary"
        onClick={() => void ask(opts).then((ok) => setAnswer(ok ? "true" : "false"))}
      >
        {label}
      </Button>
      <p className="dim">
        await ask(…) resolved <code>{answer}</code> — cancel, Escape and the backdrop all resolve false;
        the destructive dialog opens focused on cancel.
      </p>
    </Sample>
  );
}

export const Destructive: Story = {
  // the delete-release shape: red confirm, custom label, focus starts on cancel
  render: () => (
    <ConfirmProvider>
      <AskDemo
        label="delete release"
        opts={{
          title: "delete release?",
          message: "delete v0.9.1? its artifacts and manifest entry go away — this cannot be undone.",
          confirmLabel: "delete",
          danger: true,
        }}
      />
    </ConfirmProvider>
  ),
};

export const Plain: Story = {
  // the plain yes/no: primary confirm, default "ok" label
  render: () => (
    <ConfirmProvider>
      <AskDemo label="apply settings" opts={{ title: "apply now?", message: "this reconnects the session." }} />
    </ConfirmProvider>
  ),
};
