import type { Meta, StoryObj } from "@storybook/react-vite";
import { Field } from "./Field";
import { FieldRow } from "./FieldRow";
import { Input } from "./Input";
import { ReadOnlyLine } from "./ReadOnlyLine";
import { Sample } from "../story-support";

// FieldRow — the client ProfileModal's `.field-row`: two .field lines side by side, filling
// equally. Shown with editable Fields and with the read-only pair it carries in the app.
const meta = {
  title: "ui/FieldRow",
  component: FieldRow,
} satisfies Meta<typeof FieldRow>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Fields: Story = {
  render: () => (
    <Sample card>
      <FieldRow>
        <Field label="tcp port" htmlFor="f-tcp">
          <Input id="f-tcp" defaultValue="7443" />
        </Field>
        <Field label="udp port" htmlFor="f-udp">
          <Input id="f-udp" defaultValue="7443" />
        </Field>
      </FieldRow>
    </Sample>
  ),
};

export const ReadOnlyPair: Story = {
  render: () => (
    <Sample card>
      <FieldRow>
        <ReadOnlyLine id="f-tcp" label="tcp port">7443</ReadOnlyLine>
        <ReadOnlyLine id="f-udp" label="udp port">7443</ReadOnlyLine>
      </FieldRow>
    </Sample>
  ),
};
