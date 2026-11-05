import type { Meta, StoryObj } from "@storybook/react-vite";
import { Dot } from "./Dot";
import { Sample } from "../story-support";

// The CSS status disc — the client `.hero-dot` way; the server's coloured ●/○ glyph converges to
// it (plan decision). Decorative by default: the state word sits next to it, as in the server's
// clients table below. Check all four states under both toolbar themes.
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

export const ClientsTable: Story = {
  // the server clients table after task 10: the glyph text moves beside the disc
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
