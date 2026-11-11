import type { Meta, StoryObj } from "@storybook/react-vite";
import { ModalFooter } from "./ModalFooter";
import { Button } from "./Button";
import { Sample } from "../story-support";

// The modal/card footer row: action buttons + the inline-error <p> (`.btns` + `p.error` in ui.css).
// The error line is reserved even when empty (`.error` min-height) — exactly the apps' initial state.
// Plan #125 C5 contract: actions sit RIGHT with the primary LAST (ghost first), the error reads on the
// LEFT (`.btns .error` order) whatever the DOM order.
const meta = {
  title: "ui/ModalFooter",
  component: ModalFooter,
} satisfies Meta<typeof ModalFooter>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Buttons: Story = {
  render: () => (
    <Sample card>
      <ModalFooter error={null}>
        <Button variant="ghost">cancel</Button>
        <Button variant="primary">add</Button>
      </ModalFooter>
    </Sample>
  ),
};

export const WithError: Story = {
  render: () => (
    <Sample card>
      <ModalFooter error="pattern is required">
        <Button variant="ghost">cancel</Button>
        <Button variant="primary">add</Button>
      </ModalFooter>
    </Sample>
  ),
};

export const ErrorLineReserved: Story = {
  // error="" — the apps' initial state: the <p> renders empty and keeps its reserved min-height line
  render: () => (
    <Sample card>
      <ModalFooter error="">
        <Button variant="ghost">cancel</Button>
        <Button variant="primary">save</Button>
      </ModalFooter>
    </Sample>
  ),
};
