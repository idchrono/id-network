import type { Meta, StoryObj } from "@storybook/react-vite";
import { OrderedListEditor } from "./OrderedListEditor";
import { Sample } from "../story-support";

const meta = { title: "ui/OrderedListEditor", component: OrderedListEditor } satisfies Meta<typeof OrderedListEditor>;
export default meta;
type Story = StoryObj<typeof meta>;

const items = ["cloudflare", "google", "adguard"];

export const Default: Story = {
  render: () => <Sample><OrderedListEditor items={items} renderItem={(x) => <span className="mono">{x}</span>} onMove={() => {}} onRemove={() => {}} ariaLabel="forwarders" /></Sample>,
};
export const Empty: Story = {
  render: () => <Sample><OrderedListEditor items={[]} renderItem={(x) => <span>{x}</span>} empty={<span className="dim">no forwarders</span>} ariaLabel="forwarders" /></Sample>,
};
