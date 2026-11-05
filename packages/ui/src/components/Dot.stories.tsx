import type { Meta, StoryObj } from "@storybook/react-vite";
import { Dot } from "./Dot";
import { Sample } from "../story-support";

// The CSS status disc — a coloured disc drawn with CSS, not a text glyph (plan decision).
// Decorative by default: the state word sits next to it, as in the table cell below.
// Check all four states under both toolbar themes.
const meta = {
  title: "ui/Dot",
  component: Dot,
} satisfies Meta<typeof Dot>;

export default meta;
type Story = StoryObj<typeof meta>;

export const States: Story = {
  render: () => (
    <Sample>
      <p>
        <Dot state="on" /> on · <Dot state="off" /> off · <Dot state="warn" /> warn · <Dot state="err" /> err
      </p>
    </Sample>
  ),
};

export const Table: Story = {
  // the disc beside a state word in a table cell
  render: () => (
    <Sample>
      <table>
        <tbody>
          <tr>
            <td className="name">laptop-a</td>
            <td>
              <Dot state="on" /> online
            </td>
          </tr>
          <tr>
            <td className="name">phone-b</td>
            <td>
              <Dot state="off" /> offline
            </td>
          </tr>
        </tbody>
      </table>
    </Sample>
  ),
};
