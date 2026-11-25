import type { Meta, StoryObj } from "@storybook/react-vite";
import { Button } from "./Button";
import { PageHeader } from "./PageHeader";
import { Sample } from "../story-support";

const meta = { title: "ui/PageHeader", component: PageHeader } satisfies Meta<typeof PageHeader>;
export default meta;
type Story = StoryObj<typeof meta>;

export const Title: Story = { render: () => <Sample><PageHeader title="Profiles" /></Sample> };
export const WithSubtitle: Story = { render: () => <Sample><PageHeader title="DNS" subtitle="One machine-wide choice for foreign names while connected." /></Sample> };
export const WithActions: Story = { render: () => <Sample><PageHeader title="Devices" subtitle="28 mesh peers · 20 online" actions={<><Button variant="ghost">refresh</Button><Button variant="primary">+ add access rule</Button></>} /></Sample> };
