import type { Meta, StoryObj } from "@storybook/react-vite";
import { Field } from "./Field";
import { Input } from "./Input";
import { Sample } from "../story-support";

// Field — the label/controls pair inside cards (lifted from the server's ActionCard.tsx): the plain
// block label and the label.inline variant checkbox/radio rows use. Stories carry the .card hook
// the scoped `.card .field …` rules expect (Sample's card prop).
const meta = {
  title: "ui/Field",
  component: Field,
} satisfies Meta<typeof Field>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Label: Story = {
  render: () => (
    <Sample card>
      <Field label="server host (auto)">
        <Input defaultValue="host:7443" />
      </Field>
    </Sample>
  ),
};

export const LabelInline: Story = {
  render: () => (
    <Sample card>
      <Field label="enabled" inline>
        <Input variant="check" type="checkbox" defaultChecked />
      </Field>
    </Sample>
  ),
};

// The plan #66 P2 widening: htmlFor names the control (the client rows always did) and the label
// is a ReactNode, so a server row can embed its badge/mono-span the way the inline markup did.
export const LabelHtmlForBadge: Story = {
  render: () => (
    <Sample card>
      <Field label={<>password <span className="badge">password set</span></>} htmlFor="proxy-password">
        <Input id="proxy-password" type="password" defaultValue="hunter22-hunter2" />
      </Field>
    </Sample>
  ),
};

// The task 08 widening: `id` lands on the .field div itself, retiring the last raw rows the apps
// kept for their id anchors (#proxy-devices, #security-disable-form).
export const Anchored: Story = {
  render: () => (
    <Sample card>
      <Field id="proxy-devices" label="devices" htmlFor="proxy-device-select">
        <Input id="proxy-device-select" defaultValue="laptop-a" />
      </Field>
    </Sample>
  ),
};
