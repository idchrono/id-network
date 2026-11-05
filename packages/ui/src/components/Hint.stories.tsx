import type { Meta, StoryObj } from "@storybook/react-vite";
import { Hint } from "./Hint";
import { Sample } from "../story-support";

// The collapsed "how it works" explanation (details.hint in ui.css) — click the summary to open it;
// the summary text is overridable. Short hints stay plain <p>s.
const meta = {
  title: "ui/Hint",
  component: Hint,
} satisfies Meta<typeof Hint>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Collapsed: Story = {
  render: () => (
    <Sample card>
      <Hint>
        The rule leaves through the picked group’s gateway — change that on its row if needed.
        Nothing is stored until you press save.
      </Hint>
    </Sample>
  ),
};

export const CustomSummary: Story = {
  render: () => (
    <Sample card>
      <Hint summary="why this matters">
        A custom summary keeps the collapse affordance where the default words do not fit.
      </Hint>
    </Sample>
  ),
};
