import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState, type ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { Button } from "./Button";
import { ConfirmProvider, useConfirm } from "./Confirm";
import { Field } from "./Field";
import { Input } from "./Input";
import { Modal } from "./Modal";
import { MonoBlock } from "./MonoBlock";
import { Sample } from "../story-support";

// The one modal of both apps (plan #66 P5, AC1): the canonical client implementation — labelled
// role="dialog"/aria-modal, [data-autofocus] wins on open else the first control, Tab/Shift+Tab
// wrap inside the card, Escape and a click ON the backdrop call onClose, and unmount returns focus
// to the opener. Check the dialog look under both toolbar themes. Stacked dialogs (spec #321 item 19): only the topmost open
// dialog handles Tab and Escape — see "Confirm over modal".
const meta = {
  title: "ui/Modal",
  component: Modal,
} satisfies Meta<typeof Modal>;

export default meta;
type Story = StoryObj<typeof meta>;

function Demo({ title, note, children }: { title: string; note: string; children: ReactNode }) {
  const [open, setOpen] = useState(false);
  return (
    <Sample>
      <p className="dim">{note}</p>
      <Button id="opener" variant="primary" onClick={() => setOpen(true)}>
        open dialog
      </Button>
      {open && (
        <Modal title={title} onClose={() => setOpen(false)}>
          {children}
        </Modal>
      )}
    </Sample>
  );
}

export const Default: Story = {
  // click the opener, then: initial focus lands on [data-autofocus] (cancel); Tab from the last
  // control wraps to the first and Shift+Tab back; Escape closes; a click outside the card closes;
  // on close focus is back on the opener button (tab to it to feel it)
  render: () => (
    <Demo
      title="edit profile"
      note="Escape / backdrop close; Tab and Shift+Tab never leave the card; focus returns to the opener."
    >
      <p>the backdrop click only counts on the backdrop itself — anywhere in the card is safe.</p>
      <Field label="profile name">
        <Input id="m-name" defaultValue="office-vpn" />
      </Field>
      <div className="btns">
        <Button variant="primary">save</Button>
        <Button variant="ghost" data-autofocus>
          cancel
        </Button>
      </div>
    </Demo>
  ),
};

export const FirstControlFocus: Story = {
  // no [data-autofocus] anywhere: focus starts on the first focusable control (the text input)
  render: () => (
    <Demo title="generate config" note="Open — the first input takes focus; a closed <details> below is skipped by the trap.">
      <Field label="device name">
        <Input id="m-device" />
      </Field>
      <details className="hint">
        <summary>advanced</summary>
        <Input id="m-advanced" />
      </details>
      <div className="btns">
        <Button variant="primary">generate</Button>
      </div>
    </Demo>
  ),
};

// AC evidence for the behaviour moving to the kit: the markup the component EMITS (dialog roles,
// the backdrop id/class both apps' rules already target), plus the live dialog below — open it and
// exercise the trap/Escape/backdrop/focus-restore set named above; tasks 15/16 prove the same set
// in-app against the client tests (modal-confirm.test.tsx).
export const EmittedBehaviour: Story = {
  name: "Emitted behaviour",
  render: () => {
    const html = renderToStaticMarkup(
      <Modal title="revoke device" onClose={() => {}}>
        <p>revoke laptop? its config stops working immediately.</p>
        <div className="btns">
          <Button variant="danger">revoke</Button>
          <Button variant="ghost" data-autofocus>
            cancel
          </Button>
        </div>
      </Modal>,
    );
    return (
      <Sample>
        <p className="dim">
          div#modal.modal-backdrop &gt; div#modal-card.card[role=dialog][aria-modal][aria-labelledby] &gt; h2 —
          the h2 id and the labelledby pair are generated (useId), the ids are the ones both hosts share.
        </p>
        <MonoBlock>{html.replaceAll("><", ">\n<")}</MonoBlock>
      </Sample>
    );
  },
};

// The "discard changes?" shape (spec #321 item 19): the outer dialog's close handler asks through useConfirm before it really
// closes, so the confirm opens OVER an open Modal. The confirm owns the keyboard while it is up — Tab and Shift+Tab cycle its two
// buttons only, Escape closes just the confirm (the edit dialog stays, focus back on its field) and never re-asks.
function GuardedEdit() {
  const ask = useConfirm();
  const [open, setOpen] = useState(false);
  const [asked, setAsked] = useState(0);
  const requestClose = () => {
    setAsked((n) => n + 1);
    void ask({ title: "Discard changes?", message: "the edited profile name is lost.", confirmLabel: "discard", danger: true }).then(
      (ok) => ok && setOpen(false),
    );
  };
  return (
    <Sample>
      <p className="dim">
        Open, then press Escape: the confirm opens over the dialog. Tab stays in the confirm; Escape closes only the confirm.
        close requests so far: <code>{asked}</code>
      </p>
      <Button id="opener" variant="primary" onClick={() => setOpen(true)}>
        open dialog
      </Button>
      {open && (
        <Modal title="edit profile" onClose={requestClose}>
          <Field label="profile name">
            <Input id="m-name" defaultValue="office-vpn (edited)" />
          </Field>
          <div className="btns">
            <Button variant="ghost" onClick={requestClose}>
              close
            </Button>
          </div>
        </Modal>
      )}
    </Sample>
  );
}

export const ConfirmOverModal: Story = {
  name: "Confirm over modal",
  render: () => (
    <ConfirmProvider>
      <GuardedEdit />
    </ConfirmProvider>
  ),
};
