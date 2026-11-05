import type { Meta, StoryObj } from "@storybook/react-vite";
import { Card } from "./Card";
import { Button } from "./Button";
import { Field } from "./Field";
import { Input } from "./Input";
import { Sample } from "../story-support";

// The overlay/panel card: the modal/gate width behind `--w-card` (decision 1 — 480, the client
// value) and the `page` variant the tab pages render in. Check both variants under both toolbar
// themes; narrow the viewport to watch the modal card cap at calc(100vw − 40px).
const meta = {
  title: "ui/Card",
  component: Card,
} satisfies Meta<typeof Card>;

export default meta;
type Story = StoryObj<typeof meta>;

export const ModalCard: Story = {
  // the modal/gate shape: fixed width, h2/p/field hooks scoped by .card (id anchors the modal host)
  render: () => (
    <Sample>
      <Card id="modal-card">
        <h2>add device</h2>
        <p>Generate a config for a new client — it can be applied once.</p>
        <Field label="device name">
          <Input id="add-device-name" defaultValue="laptop" />
        </Field>
        <div className="btns">
          <Button variant="primary">generate</Button>
          <Button variant="ghost">cancel</Button>
        </div>
      </Card>
    </Sample>
  ),
};

export const PageStrip: Story = {
  // the tab-page strip: full width, readable prose, compact fields (.card.page rules)
  render: () => (
    <Sample>
      <Card page id="security-card">
        <h2>security</h2>
        <p>
          Prose in the strip stays readable on wide screens — `.card.page p` caps it at 70ch while
          the card itself spans the page.
        </p>
        <Field label="admin token">
          <Input id="security-token" type="password" placeholder="current token" />
        </Field>
        <div className="btns">
          <Button variant="primary">save</Button>
        </div>
      </Card>
    </Sample>
  ),
};

export const GateForm: Story = {
  // element="form" — the gate card IS a form: implicit Enter-submit on the token input, id kept
  // (#gate-form); the .card look is unchanged, only the tag differs (task 12's wrapper goes away)
  render: () => (
    <Sample>
      <Card element="form" id="gate-form" onSubmit={(e) => e.preventDefault()}>
        <h2>admin token</h2>
        <Field label="token">
          <Input id="gate-token" type="password" placeholder="paste the token" autoFocus />
        </Field>
        <div className="btns">
          <Button variant="primary" type="submit">
            unlock
          </Button>
        </div>
      </Card>
      <p className="dim">focused in the token field, Enter submits the FORM — no click needed.</p>
    </Sample>
  ),
};
