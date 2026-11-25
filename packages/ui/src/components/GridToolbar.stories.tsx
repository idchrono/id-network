import type { Meta, StoryObj } from "@storybook/react-vite";
import { Button } from "./Button";
import { GridToolbar } from "./GridToolbar";
import { PencilIcon, TrashIcon } from "./Icon";
import { Select } from "./Select";
import { Td } from "./Td";
import { Tr } from "./Tr";
import { Sample } from "../story-support";

// The grid-toolbar (plan #125 C3) and the shared action tracks (C4). Resize below 600 px: the toolbar
// collapses to one control per line; the action cell keeps its right-edge track.
const meta = {
  title: "ui/GridToolbar",
  component: GridToolbar,
} satisfies Meta<typeof GridToolbar>;

export default meta;
type Story = StoryObj<typeof meta>;

export const CaptureBar: Story = {
  // the C3 proof: the filter fills, the selects + button keep their max-content tracks — pick the
  // longest option and the button does not move
  render: () => (
    <Sample>
      <GridToolbar>
        <input className="gt-fill" defaultValue="domain:example.com and more typed filter text to stretch the fill track" />
        <Select defaultValue="any">
          <option value="any">any direction</option>
          <option value="out">outbound only, through the exit tunnel and the rules above</option>
        </Select>
        <Select defaultValue="seen">
          <option value="seen">order: last seen</option>
          <option value="bytes">order: total bytes transferred</option>
        </Select>
        <Button variant="ghost">add rule</Button>
      </GridToolbar>
    </Sample>
  ),
};

export const CenteredCount: Story = {
  // the `gt-center` variant — the count + "show more" line under the server clients table
  render: () => (
    <Sample>
      <GridToolbar center>
        <span className="dim">showing 20 of 137</span>
        <Button variant="ghost">show more</Button>
      </GridToolbar>
    </Sample>
  ),
};

export const RowActionTracks: Story = {
  // the C4 proof: an icon-only row and a text-button row share the right-edge track of the column
  render: () => (
    <Sample>
      <table className="rt">
        <tbody>
          <Tr>
            <Td>office-gateway-frankfurt-primary</Td>
            <Td className="row-actions">
              <Button variant="ghost" aria-label="details">
                <PencilIcon />
              </Button>
              <Button variant="ghost" aria-label="revoke">
                <TrashIcon />
              </Button>
            </Td>
          </Tr>
          <Tr>
            <Td>alice-phone</Td>
            <Td className="row-actions">
              <Button variant="ghost">details</Button>
              <Button variant="ghost" className="danger">
                revoke
              </Button>
            </Td>
          </Tr>
        </tbody>
      </table>
    </Sample>
  ),
};
