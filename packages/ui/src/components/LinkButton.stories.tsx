import type { Meta, StoryObj } from "@storybook/react-vite";
import { LinkButton } from "./LinkButton";
import { Sample } from "../story-support";

// The button look on a real anchor — the join page's "open in the app" deep link.
const meta = {
  title: "ui/LinkButton",
  component: LinkButton,
} satisfies Meta<typeof LinkButton>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Variants: Story = {
  render: () => (
    <Sample>
      <div style={{ display: "flex", gap: 8 }}>
        <LinkButton href="#default">default</LinkButton>
        <LinkButton href="#primary" variant="primary">open in the app</LinkButton>
        <LinkButton href="#ghost" variant="ghost">ghost</LinkButton>
      </div>
    </Sample>
  ),
};
