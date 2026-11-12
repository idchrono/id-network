import type { Meta, StoryObj } from "@storybook/react-vite";
import { CheckList } from "./CheckList";
import { Checkbox } from "./Checkbox";
import { Sample } from "../story-support";

// The multi-select list: one checkbox line per item, laid out in a responsive grid — the proxies' allowed-devices list.
const meta = {
  title: "ui/CheckList",
  component: CheckList,
} satisfies Meta<typeof CheckList>;

export default meta;
type Story = StoryObj<typeof meta>;

const DEVICES = [
  "office-gateway-frankfurt-primary-exit-node-01",
  "alice-phone",
  "bob-laptop",
  "conference-room-display-building-b-floor-3-east-wing",
  "build-agent-07",
  "pixel-8-pro",
];

export const Devices: Story = {
  render: () => (
    <Sample>
      <CheckList id="allowed-devices">
        {DEVICES.map((name, i) => (
          <Checkbox key={name} bare defaultChecked={i % 3 === 0}>
            {" " + name}
          </Checkbox>
        ))}
      </CheckList>
    </Sample>
  ),
};

export const Empty: Story = {
  render: () => (
    <Sample>
      <CheckList>
        <p className="dim">no devices yet.</p>
      </CheckList>
    </Sample>
  ),
};
