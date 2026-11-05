import type { Meta, StoryObj } from "@storybook/react-vite";
import { Input } from "./Input";
import { Sample } from "../story-support";
import { SettingLine } from "./SettingLine";

// SettingLine — the client's `.toggle-line`: a plain checkbox + its long explanation on one flex
// line (observe-only capture, the traffic-rules section switches). The control is an ordinary
// checkbox input; `.section-switch`-style tightening in a section head stays an app-side override.
const meta = {
  title: "ui/SettingLine",
  component: SettingLine,
} satisfies Meta<typeof SettingLine>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Off: Story = {
  render: () => (
    <Sample card>
      <SettingLine>
        <Input id="observe-dns" type="checkbox" /> observe-only capture{" "}
        <span className="dim">
          (no rules needed — records every name this machine resolves while connected)
        </span>
      </SettingLine>
    </Sample>
  ),
};

export const On: Story = {
  render: () => (
    <Sample card>
      <SettingLine>
        <Input id="observe-dns" type="checkbox" defaultChecked /> observe-only capture{" "}
        <span className="dim">(no rules needed)</span>
      </SettingLine>
    </Sample>
  ),
};

export const Disabled: Story = {
  render: () => (
    <Sample card>
      <SettingLine>
        <Input id="observe-dns" type="checkbox" disabled /> observe-only capture{" "}
        <span className="dim">(connect first)</span>
      </SettingLine>
    </Sample>
  ),
};
