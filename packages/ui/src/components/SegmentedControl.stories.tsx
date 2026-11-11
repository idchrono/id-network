import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { SegmentedControl } from "./SegmentedControl";
import { Sample } from "../story-support";

const meta = { title: "ui/SegmentedControl", component: SegmentedControl } satisfies Meta<typeof SegmentedControl>;
export default meta;
type Story = StoryObj<typeof meta>;

const modes = [{ value: "full", label: "Full tunnel" }, { value: "mesh", label: "Mesh only" }] as const;
const transports = [{ value: "udp", label: "UDP" }, { value: "tcp", label: "TCP" }] as const;

function Demo({ options, initial }: { options: readonly { value: string; label: string }[]; initial: string }) {
  const [value, setValue] = useState(initial);
  return <Sample><SegmentedControl value={value} options={options} onChange={setValue} ariaLabel="demo choice" /></Sample>;
}

export const TwoOptions: Story = { render: () => <Demo options={modes} initial="full" /> };
export const Transport: Story = { render: () => <Demo options={transports} initial="udp" /> };
export const Disabled: Story = { render: () => <Sample><SegmentedControl value="full" options={modes} onChange={() => {}} ariaLabel="disabled choice" disabled /></Sample> };
