import type { Meta, StoryObj } from "@storybook/react-vite";
import { Checkbox } from "./Checkbox";
import { Field } from "./Field";
import { Sample } from "../story-support";

// Checkbox — the server's `div.check > label.inline` idiom (ProxyPage / BackupsPage): the .check
// div carries the line margin, label.inline lays the control and its text on one line, the input
// keeps its `check` class (width: auto). `bare` renders the in-field variant the ProxyPage radio
// pair and the device-check list use — label.inline without the wrapper div. Stories sit inside a
// .card, where the idiom lives.
const meta = {
  title: "ui/Checkbox",
  component: Checkbox,
} satisfies Meta<typeof Checkbox>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Unchecked: Story = {
  render: () => (
    <Sample card>
      <Checkbox id="proxy-enabled"> run the SOCKS5 proxy</Checkbox>
    </Sample>
  ),
};

export const Checked: Story = {
  render: () => (
    <Sample card>
      <Checkbox id="proxy-enabled" defaultChecked> run the SOCKS5 proxy</Checkbox>
    </Sample>
  ),
};

export const Disabled: Story = {
  render: () => (
    <Sample card>
      <Checkbox id="proxy-http-enabled" defaultChecked disabled> run the HTTP proxy</Checkbox>
    </Sample>
  ),
};

export const RadioPairInField: Story = {
  render: () => (
    <Sample card>
      <Field label="allowed devices">
        <Checkbox bare type="radio" name="proxy-mode" defaultChecked> every active device</Checkbox>
        <Checkbox bare type="radio" name="proxy-mode"> only the devices checked below</Checkbox>
      </Field>
    </Sample>
  ),
};

export const DeviceCheckList: Story = {
  render: () => (
    <Sample card>
      <Field label="allowed devices">
        <Checkbox bare defaultChecked> laptop-a</Checkbox>
        <Checkbox bare> phone-b</Checkbox>
      </Field>
    </Sample>
  ),
};
