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
