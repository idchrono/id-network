import type { Meta, StoryObj } from "@storybook/react-vite";
import { Button } from "./Button";
import { InlineNotice } from "./InlineNotice";
import { Sample } from "../story-support";

const meta = { title: "ui/InlineNotice", component: InlineNotice } satisfies Meta<typeof InlineNotice>;
export default meta;
type Story = StoryObj<typeof meta>;

export const Info: Story = { render: () => <Sample><InlineNotice title="Machine-wide">Routing mode applies at the next connect.</InlineNotice></Sample> };
export const Warning: Story = { render: () => <Sample><InlineNotice tone="warn" title="2 DoH errors">The chain is still serving from google.</InlineNotice></Sample> };
export const ErrorWithAction: Story = { render: () => <Sample><InlineNotice tone="err" title="Server did not accept the connection." actions={<Button variant="ghost">Run diagnostics</Button>}>The device may be revoked.</InlineNotice></Sample> };
