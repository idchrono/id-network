import type { Meta, StoryObj } from "@storybook/react-vite";
import { Button } from "./Button";
import { RowGrid, RowsGrid, RowSpan } from "./RowsGrid";
import { Select } from "./Select";
import { Sample } from "../story-support";

// The rows-grid contract (plan #125 C1/C2): the label column is `max-content` and the control column
// shared — short and long labels must keep ONE control vertical (resize the window below 600 px to see
// the compact collapse: one column, the label above its control).
const meta = {
  title: "ui/RowsGrid",
  component: RowsGrid,
} satisfies Meta<typeof RowsGrid>;

export default meta;
type Story = StoryObj<typeof meta>;

export const ShortAndLongLabels: Story = {
  // the C1 proof: three labels of very different widths, all three selects on one x
  render: () => (
    <Sample>
      <RowsGrid>
        <RowGrid label="Transport" htmlFor="rg-transport">
          <Select id="rg-transport" defaultValue="udp">
            <option value="udp">UDP</option>
            <option value="tcp">TCP</option>
          </Select>
        </RowGrid>
        <RowGrid label="Routing mode" htmlFor="rg-mode">
          <Select id="rg-mode" defaultValue="full">
            <option value="full">Full tunnel</option>
            <option value="mesh">Mesh only</option>
          </Select>
        </RowGrid>
        <RowGrid label="Exit node for all traffic not claimed by an app group or a domain rule" htmlFor="rg-gw">
          <Select id="rg-gw" defaultValue="auto">
            <option value="auto">auto (first available)</option>
          </Select>
        </RowGrid>
      </RowsGrid>
    </Sample>
  ),
};

export const WithHintAndAction: Story = {
  // RowSpan hint lines and a button cell — the Connection-card / add-app-path shapes
  render: () => (
    <Sample>
      <RowsGrid>
        <RowGrid label="Domain" htmlFor="rg-domain">
          <input id="rg-domain" defaultValue="example.com" />
        </RowGrid>
        <RowSpan className="dim">the first matching rule wins — grouped by the static sections below</RowSpan>
        <RowGrid label="Add by path" htmlFor="rg-path">
          <input id="rg-path" defaultValue="/Applications/Firefox.app" /> <Button variant="ghost">add</Button>
        </RowGrid>
      </RowsGrid>
    </Sample>
  ),
};
