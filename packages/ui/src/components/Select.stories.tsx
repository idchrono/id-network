import type { Meta, StoryObj } from "@storybook/react-vite";
import { Field } from "./Field";
import { Select } from "./Select";
import { Sample } from "../story-support";

// The select primitive — a bare `select` styled by ui.css's forms zone (the client's `select` twin
// absorbed: box + width auto, min 220, max 340), options passed as children exactly as the app
// markup renders them. The WithField story shows the modal form row as the apps compose it, inside
// the .card hook; the same rules render it in either app (no per-app twin).
const meta = {
  title: "ui/Select",
  component: Select,
} satisfies Meta<typeof Select>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Plain: Story = {
  render: () => (
    <Sample>
      <Select defaultValue="block" aria-label="action">
        <option value="block">block</option>
        <option value="allow">allow</option>
      </Select>
    </Sample>
  ),
};

export const Disabled: Story = {
  render: () => (
    <Sample>
      <Select defaultValue="mesh-only" disabled aria-label="route mode">
        <option value="mesh-only">mesh only</option>
      </Select>
    </Sample>
  ),
};

export const WithField: Story = {
  render: () => (
    <Sample card>
      <Field label="DNS for foreign names" htmlFor="dns-mode">
        <Select id="dns-mode" defaultValue="system">
          <option value="system">Don&apos;t touch system DNS (default)</option>
          <option value="direct-doh">DoH, direct — from this machine&apos;s own connection</option>
        </Select>
      </Field>
    </Sample>
  ),
};
