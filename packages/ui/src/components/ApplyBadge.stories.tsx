import type { Meta, StoryObj } from "@storybook/react-vite";
import { ApplyBadge } from "./ApplyBadge";
import { Sample } from "../story-support";

// The apply-semantics icon (client idiom): one quiet glyph per kind — bolt = live, rotate = next
// connect, floppy = on save, radio waves = re-registration. data-apply + apply-{kind} classes stay
// as CSS/test hooks; hover brightens (hover a glyph in the canvas). Every kind below — the same
// look under both toolbar themes.
const meta = {
  title: "ui/ApplyBadge",
  component: ApplyBadge,
} satisfies Meta<typeof ApplyBadge>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Kinds: Story = {
  render: () => (
    <Sample>
      <p>
        route mode <ApplyBadge kind="live" /> · transport <ApplyBadge kind="next-connect" /> · DNS servers{" "}
        <ApplyBadge kind="on-save" /> · advertised exit <ApplyBadge kind="re-register" />
      </p>
    </Sample>
  ),
};

export const InAFieldLabel: Story = {
  // how the apps place it: inside a field label, right after the setting name
  render: () => (
    <Sample card>
      <label>
        gateway selection <ApplyBadge kind="next-connect" />
      </label>
    </Sample>
  ),
};

export const WordingOverride: Story = {
  // `wording` replaces the tooltip + accessible wording while the kind keeps its glyph and hooks —
  // the App rules head on Linux / macOS: live, but the section switch still waits for the next connect
  render: () => (
    <Sample>
      <p>
        app rules{" "}
        <ApplyBadge kind="live" wording="while app rules are on, saved edits reach new connections within seconds — switching the section on or off applies at the next connect" />
      </p>
    </Sample>
  ),
};
