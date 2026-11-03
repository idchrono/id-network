import type { Meta, StoryObj } from "@storybook/react-vite";
import { Field } from "./Field";
import { Input } from "./Input";
import { Sample } from "../story-support";

// The shared input: bare `input` (ui.css) + the `check` variant for checkbox/radio rows; the
// with-Field story shows the pair as the apps compose it (sample renders inside a .card hook,
// where field/input rules apply).
const meta = {
  title: "ui/Input",
  component: Input,
} satisfies Meta<typeof Input>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Plain: Story = {
  render: () => (
    <Sample>
      <div style={{ width: 240 }}>
        <Input placeholder="admin token" />
      </div>
    </Sample>
  ),
};

export const Check: Story = {
  render: () => (
    <Sample>
      <Input variant="check" type="checkbox" defaultChecked />
    </Sample>
  ),
};

export const WithField: Story = {
  render: () => (
    <Sample card>
      <Field label="device name">
        <Input defaultValue="laptop-a" />
      </Field>
    </Sample>
  ),
};
