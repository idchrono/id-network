import type { Meta, StoryObj } from "@storybook/react-vite";
import { FieldRow } from "./FieldRow";
import { ReadOnlyLine } from "./ReadOnlyLine";
import { Sample } from "../story-support";

// ReadOnlyLine — the client ProfileModal's read-only "label: value" row: the span label twin
// (.card .field .field-label) + the value in .mono, the optional id on the VALUE element. Pair two
// in a FieldRow for the side-by-side facts line.
const meta = {
  title: "ui/ReadOnlyLine",
  component: ReadOnlyLine,
} satisfies Meta<typeof ReadOnlyLine>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Plain: Story = {
  render: () => (
    <Sample card>
      <ReadOnlyLine id="f-host" label="server host">mesh.example:7443</ReadOnlyLine>
      <ReadOnlyLine id="f-device" label="device name">— (this machine&apos;s hostname)</ReadOnlyLine>
    </Sample>
  ),
};

export const InFieldRow: Story = {
  render: () => (
    <Sample card>
      <FieldRow>
        <ReadOnlyLine id="f-tcp" label="tcp port">7443</ReadOnlyLine>
        <ReadOnlyLine id="f-udp" label="udp port">7443</ReadOnlyLine>
      </FieldRow>
    </Sample>
  ),
};
