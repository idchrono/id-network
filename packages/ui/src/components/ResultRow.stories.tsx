import type { Meta, StoryObj } from "@storybook/react-vite";
import { ResultRow } from "./ResultRow";
import { Sample } from "../story-support";

const meta = { title: "ui/ResultRow", component: ResultRow } satisfies Meta<typeof ResultRow>;
export default meta;
type Story = StoryObj<typeof meta>;

export const Pass: Story = { render: () => <Sample><ResultRow status="pass" title="Server TCP reachability" detail=":443 · 12 ms" meta="12 ms" /></Sample> };
export const WarnWithHint: Story = { render: () => <Sample><ResultRow status="warn" title="DoH providers reachable" detail="cloudflare 503" hint="The chain is still serving from google." meta="1.2 s" /></Sample> };
export const FailWithHint: Story = { render: () => <Sample><ResultRow status="fail" title="Gateway egress" detail="echo timed out" hint="Check the exit node and retry." meta="timed out" /></Sample> };
