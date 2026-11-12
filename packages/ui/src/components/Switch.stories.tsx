import type { Meta, StoryObj } from "@storybook/react-vite";
import { Switch } from "./Switch";
import { Sample } from "../story-support";

const meta = { title: "ui/Switch", component: Switch } satisfies Meta<typeof Switch>;
export default meta;
type Story = StoryObj<typeof meta>;

export const Off: Story = { render: () => <Sample><Switch checked={false} ariaLabel="demo switch" onChange={() => {}} /></Sample> };
export const On: Story = { render: () => <Sample><Switch checked ariaLabel="demo switch" onChange={() => {}} /></Sample> };
export const WithLabel: Story = { render: () => <Sample><Switch checked={false} ariaLabel="domain rules" label="Domain rules" onChange={() => {}} /></Sample> };

export const Block: Story = {
  render: () => (
    <Sample>
      <Switch block checked ariaLabel="run the SOCKS5 proxy" label="run the SOCKS5 proxy" onChange={() => {}} />
      <Switch block checked={false} ariaLabel="run the HTTP proxy" label="run the HTTP proxy" onChange={() => {}} />
    </Sample>
  ),
};
export const Small: Story = { render: () => <Sample><Switch checked ariaLabel="group enabled" size="sm" onChange={() => {}} /></Sample> };
export const Disabled: Story = { render: () => <Sample><Switch checked disabled ariaLabel="disabled switch" onChange={() => {}} /></Sample> };
