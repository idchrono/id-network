import type { Meta, StoryObj } from "@storybook/react-vite";
import { Sample } from "../story-support";
import { Textarea } from "./Textarea";

// The textarea primitive — a bare `textarea` on ui.css's forms mono box (the ImportModal's
// config-JSON paste area), one look in both apps.
const meta = {
  title: "ui/Textarea",
  component: Textarea,
} satisfies Meta<typeof Textarea>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Plain: Story = {
  render: () => (
    <Sample>
      <Textarea
        aria-label="config JSON"
        placeholder='{"server": "…", "serverPubHex": "…", "nodeKeyHex": "…"}'
        defaultValue=""
      />
    </Sample>
  ),
};

export const Filled: Story = {
  render: () => (
    <Sample>
      <Textarea aria-label="config JSON" defaultValue={'{"server": "mesh.example:7443", "serverPubHex": "9f2c…"}'} />
    </Sample>
  ),
};

export const Disabled: Story = {
  render: () => (
    <Sample>
      <Textarea aria-label="config JSON" placeholder="import a config first" disabled />
    </Sample>
  ),
};
