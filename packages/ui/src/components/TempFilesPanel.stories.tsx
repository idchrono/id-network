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

// The server host (spec #237 S4) names its own debris classes and windows in the hint — the same panel, the honest copy.
export const ServerDebris: Story = {
  render: () => (
    <Sample>
      <TempFilesPanel
        items={[
          { id: "release-staging", label: "abandoned release uploads", root: "/var/lib/idnet-server/downloads", bytes: 188_743_680, count: 1 },
          { id: "backup-part", label: "crashed backup writes", root: "/var/lib/idnet-server/backups", bytes: 12_582_912, count: 1 },
          { id: "data-tmp", label: "abandoned data writes", root: "/var/lib/idnet-server", bytes: 24_576, count: 2 },
        ]}
        onClean={() => {}}
        hint={
          <p>
            Each row is one class of abandoned debris — a release upload interrupted before its publish, a crashed backup&rsquo;s
            half-written archive, half-finished store or download writes. Clean deletes exactly the rows listed: a staged release
            this server can still publish, an upload or backup in progress, and anything younger than its window are never listed
            and never removed. A file that refuses deletion — a permissions corner, a vanished race — stays and the rest of the
            sweep still goes.
          </p>
        }
      />
    </Sample>
  ),
};

// …and its empty state names the same server classes, not the client's.
export const ServerEmpty: Story = {
  render: () => (
    <Sample>
      <TempFilesPanel
        items={[]}
        onClean={() => {}}
        emptyText="no temporary files — abandoned release uploads, crashed backup writes and stale store or download writes all left no debris."
      />
    </Sample>
  ),
};
