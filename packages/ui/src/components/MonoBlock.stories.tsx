import type { Meta, StoryObj } from "@storybook/react-vite";
import { MonoBlock } from "./MonoBlock";
import { Sample } from "../story-support";

// The selectable monospace block: `cfg` — the server's <pre class="cfg"> join-link/config box — and
// `link`, the join page's user-select-all URL box. Check the scroll of cfg with long content.
const meta = {
  title: "ui/MonoBlock",
  component: MonoBlock,
} satisfies Meta<typeof MonoBlock>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Cfg: Story = {
  render: () => (
    <Sample card>
      <MonoBlock>{"idnet join https://admin.example.invalid/join/9f2c…\n# or download the config and import it in the app"}</MonoBlock>
    </Sample>
  ),
};

export const Link: Story = {
  // id pass-through (task 08): the box stays addressable for app-side anchoring
  render: () => (
    <Sample card>
      <MonoBlock variant="link" id="join-link">https://admin.example.invalid/join/9f2c41ab77d0e5b1</MonoBlock>
    </Sample>
  ),
};

export const CfgScrolls: Story = {
  // long content scrolls inside the 300 px cap (pre.cfg max-height)
  render: () => (
    <Sample card>
      <MonoBlock>{Array.from({ length: 40 }, (_, i) => `interface wg0 address 10.64.0.${i + 2}/24`).join("\n")}</MonoBlock>
    </Sample>
  ),
};
