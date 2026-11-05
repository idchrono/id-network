import type { Meta, StoryObj } from "@storybook/react-vite";
import { IconButton } from "./IconButton";
import { CopyIcon, PencilIcon, TrashIcon } from "./Icon";
import { Sample } from "../story-support";

// The glyph-only button with a GUARANTEED accessible name (label → aria-label, title unless a
// richer one is passed) — the row-actions idiom. Inspect the a11y tree: the button reads its label,
// never "button".
const meta = {
  title: "ui/IconButton",
  component: IconButton,
} satisfies Meta<typeof IconButton>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {
  render: () => (
    <Sample>
      <IconButton label="copy">
        <CopyIcon />
      </IconButton>
    </Sample>
  ),
};

export const Danger: Story = {
  render: () => (
    <Sample>
      <IconButton className="danger" label="delete" title="delete this rule">
        <TrashIcon />
      </IconButton>
    </Sample>
  ),
};

export const Disabled: Story = {
  render: () => (
    <Sample>
      <IconButton label="rename" disabled>
        <PencilIcon />
      </IconButton>
    </Sample>
  ),
};

export const InRowActions: Story = {
  // the row-action host (.row-actions scopes the small button box) — a short name, a rich tooltip
  render: () => (
    <Sample card>
      <table role="table">
        <tbody>
          <tr role="row">
            <td role="cell" className="row-actions">
              <IconButton label="ip" title="copy overlay IP">
                <CopyIcon />
              </IconButton>
              <IconButton className="danger" label="delete" title="delete this peer">
                <TrashIcon />
              </IconButton>
            </td>
          </tr>
        </tbody>
      </table>
    </Sample>
  ),
};
