import type { Meta, StoryObj } from "@storybook/react-vite";
import {
  CheckIcon,
  ChevronDownIcon,
  ChevronRightIcon,
  ChevronUpIcon,
  CopyIcon,
  DownloadIcon,
  HelpIcon,
  PencilIcon,
  PlusIcon,
  SearchIcon,
  ShieldOffIcon,
  TrashIcon,
} from "./Icon";
import { Sample } from "../story-support";

// The shared inline-SVG glyph set — every glyph aria-hidden, sized by .icon (14 px), inheriting
// currentColor. The accessible name lives on the surrounding button (see ui/IconButton).
const meta = {
  title: "ui/Icon",
  component: CopyIcon,
} satisfies Meta<typeof CopyIcon>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Set: Story = {
  render: () => (
    <Sample>
      <p style={{ display: "flex", gap: 10, alignItems: "center", flexWrap: "wrap" }}>
        <CopyIcon />
        <PlusIcon />
        <TrashIcon />
        <PencilIcon />
        <HelpIcon />
        <ChevronDownIcon />
        <ChevronRightIcon />
        <ChevronUpIcon />
        <ShieldOffIcon />
        <CheckIcon />
        <DownloadIcon />
        <SearchIcon />
      </p>
    </Sample>
  ),
};

export const InheritsColor: Story = {
  // currentColor: the glyph follows the text colour of its host (the danger row action reads red)
  render: () => (
    <Sample>
      <p style={{ color: "var(--err)" }}>
        <TrashIcon /> glyph in a danger context
      </p>
      <p className="dim">
        <HelpIcon /> glyph in a dim context
      </p>
    </Sample>
  ),
};
