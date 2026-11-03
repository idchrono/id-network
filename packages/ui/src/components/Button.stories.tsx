import type { Meta, StoryObj } from "@storybook/react-vite";
import { Button } from "./Button";
import { Sample } from "../story-support";

// The shared button: bare `button` + the existing modifier classes (ui.css owns the shared rules —
// hover/focus show on interaction; each app layers its own overrides on top, see Button.tsx).
const meta = {
  title: "ui/Button",
  component: Button,
} satisfies Meta<typeof Button>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {
  render: () => (
    <Sample>
      <Button>plain button</Button>
    </Sample>
  ),
};

export const Primary: Story = {
  render: () => (
    <Sample>
      <Button variant="primary">primary</Button>
    </Sample>
  ),
};

export const Ghost: Story = {
  render: () => (
    <Sample>
      <Button variant="ghost">ghost</Button>
    </Sample>
  ),
};

export const Danger: Story = {
  render: () => (
    <Sample>
      <Button variant="danger">danger</Button>
    </Sample>
  ),
};

export const Disabled: Story = {
  render: () => (
    <Sample>
      <Button disabled>disabled</Button>
    </Sample>
  ),
};

// .wide is the server-only modifier (full-width submit under a field) — its rule stays in the
// server's style.css, so in Storybook the button shows with the shared base look + the class.
export const Wide: Story = {
  render: () => (
    <Sample>
      <div style={{ width: 240 }}>
        <Button variant="wide">wide</Button>
      </div>
    </Sample>
  ),
};
