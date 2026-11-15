import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { SegmentedControl } from "./SegmentedControl";
import { Sample } from "../story-support";

const meta = { title: "ui/SegmentedControl", component: SegmentedControl } satisfies Meta<typeof SegmentedControl>;
export default meta;
type Story = StoryObj<typeof meta>;

const exitTargets = [{ value: "auto", label: "auto (first available)" }, { value: "gw1", label: "frankfurt (10.0.0.11)" }] as const;
const transports = [{ value: "udp", label: "UDP" }, { value: "tcp", label: "TCP" }] as const;

function Demo({ options, initial }: { options: readonly { value: string; label: string }[]; initial: string }) {
  const [value, setValue] = useState(initial);
  return <Sample><SegmentedControl value={value} options={options} onChange={setValue} ariaLabel="demo choice" /></Sample>;
}

export const TwoOptions: Story = { render: () => <Demo options={exitTargets} initial="auto" /> };
export const Transport: Story = { render: () => <Demo options={transports} initial="udp" /> };
export const Disabled: Story = { render: () => <Sample><SegmentedControl value="udp" options={transports} onChange={() => {}} ariaLabel="disabled choice" disabled /></Sample> };
