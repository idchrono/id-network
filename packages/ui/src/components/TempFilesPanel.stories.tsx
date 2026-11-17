import type { Meta, StoryObj } from "@storybook/react-vite";
import { TempFilesPanel } from "./TempFilesPanel";
import { Sample } from "../story-support";

// The temporary-files card in its three states (spec #237 S3): populated (total + one row per debris class),
// busy (the clean press in flight), and empty (nothing was left behind — the button is off, there is nothing to offer).
const meta = {
  title: "ui/TempFilesPanel",
  component: TempFilesPanel,
} satisfies Meta<typeof TempFilesPanel>;

export default meta;
type Story = StoryObj<typeof meta>;

const ITEMS = [
  { id: "update-downloads", label: "downloaded updates", root: "/tmp", bytes: 74_711_816, count: 2 },
  { id: "exe-leftovers", label: "crashed-update binaries", root: "/usr/local/bin", bytes: 38_400_000, count: 1 },
  { id: "settings-tmp", label: "abandoned settings writes", root: "/home/alice/.config/idnet", bytes: 20_480, count: 3 },
];

export const Populated: Story = {
  render: () => (
    <Sample>
      <TempFilesPanel items={ITEMS} onClean={() => {}} />
    </Sample>
  ),
};

export const Busy: Story = {
  render: () => (
    <Sample>
      <TempFilesPanel items={ITEMS} busy onClean={() => {}} />
    </Sample>
  ),
};

export const Empty: Story = {
  render: () => (
    <Sample>
      <TempFilesPanel items={[]} onClean={() => {}} />
    </Sample>
  ),
};
