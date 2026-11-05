import type { Meta, StoryObj } from "@storybook/react-vite";
import { TableWrap } from "./TableWrap";
import { Sample } from "../story-support";

// The horizontal-scroll table box: the table scrolls inside the wrap instead of widening its card
// (`.table-wrap` in ui.css). Check under both toolbar themes; narrow the viewport to see it scroll.
const meta = {
  title: "ui/TableWrap",
  component: TableWrap,
} satisfies Meta<typeof TableWrap>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {
  render: () => (
    <Sample>
      <TableWrap>
        <table className="rt" role="table">
          <thead>
            <tr role="row">
              <th role="columnheader">name</th>
              <th role="columnheader">overlay ip</th>
              <th role="columnheader">last seen</th>
              <th role="columnheader">status</th>
            </tr>
          </thead>
          <tbody>
            <tr role="row">
              <td role="cell" data-label="name" className="name">
                laptop
              </td>
              <td role="cell" data-label="overlay ip">
                10.64.0.2
              </td>
              <td role="cell" data-label="last seen">
                2m ago
              </td>
              <td role="cell" data-label="status">
                <span className="badge">online</span>
              </td>
            </tr>
          </tbody>
        </table>
      </TableWrap>
    </Sample>
  ),
};

export const InACard: Story = {
  // the call-site host: the wrap inside a .card, scrolling horizontally over its full width
  render: () => (
    <Sample card>
      <TableWrap>
        <table className="rt" role="table">
          <thead>
            <tr role="row">
              <th role="columnheader">pattern</th>
              <th role="columnheader">gateway</th>
              <th role="columnheader">rule detail column wide enough to need a scroll on a phone</th>
            </tr>
          </thead>
          <tbody>
            <tr role="row">
              <td role="cell" data-label="pattern">example\.ru</td>
              <td role="cell" data-label="gateway">10.64.0.9</td>
              <td role="cell" data-label="rule detail column wide enough to need a scroll on a phone">via this device’s own internet</td>
            </tr>
          </tbody>
        </table>
      </TableWrap>
    </Sample>
  ),
};
