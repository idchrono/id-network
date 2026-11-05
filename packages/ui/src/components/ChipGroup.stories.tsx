import { useState } from "react";
import type { Meta, StoryObj } from "@storybook/react-vite";
import { ChipGroup } from "./ChipGroup";
import { Sample } from "../story-support";

// The filter/preset chip strip: one pressed chip (aria-pressed), the group named for the a11y tree
// — the peer-bar idiom, same shape as the server's dashboard range selector. Click to move the pick.
const meta = {
  title: "ui/ChipGroup",
  component: ChipGroup,
} satisfies Meta<typeof ChipGroup>;

export default meta;
type Story = StoryObj<typeof meta>;

const PEERS = [
  { value: "all", label: "all" },
  { value: "online", label: "online" },
  { value: "blocked", label: "blocked" },
];

function PeerChips() {
  const [value, setValue] = useState("all");
  return <ChipGroup options={PEERS} value={value} onChange={setValue} label="show" />;
}

export const Filter: Story = {
  render: () => (
    <Sample>
      <PeerChips />
    </Sample>
  ),
};

function RangeChips() {
  const [value, setValue] = useState("4");
  return (
    <ChipGroup
      options={[
        { value: "1", label: "1h", title: "last hour" },
        { value: "4", label: "4h", title: "last 4 hours" },
        { value: "12", label: "12h", title: "last 12 hours" },
      ]}
      value={value}
      onChange={setValue}
      label="history range"
    />
  );
}

export const Range: Story = {
  render: () => (
    <Sample>
      <RangeChips />
    </Sample>
  ),
};

export const NothingPressed: Story = {
  render: () => (
    <Sample>
      <ChipGroup options={PEERS} value={null} onChange={() => undefined} label="show" />
    </Sample>
  ),
};
