import type { Meta, StoryObj } from "@storybook/react-vite";
import { Text } from "./Text";
import { Sample } from "../story-support";

// The inline text tones — dim / warn / mono — the two apps hand-wrote as `.dim`, `.warn-text` vs
// `.warn`, and `.mono` (see Text.tsx for the merge). `as="p"` for paragraph warnings.
const meta = {
  title: "ui/Text",
  component: Text,
  // the stories render composed lines — the args satisfy the required children for StoryObj
  // typing (strict tsc) while each render supplies its own tones
  args: { tone: "dim", children: "text" },
} satisfies Meta<typeof Text>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Tones: Story = {
  render: () => (
    <Sample>
      <p>
        <Text tone="dim">dim</Text> plain <Text tone="warn">warn</Text>{" "}
        <Text tone="mono">mono</Text>
      </p>
    </Sample>
  ),
};

export const WarnLine: Story = {
  // the paragraph variant: <Text as="p" tone="warn"> replaces the hand-written <p class="warn…">;
  // the id pass-through (task 08) keeps #peers-lan-warn — the client's real anchor for this
  // collision warning — addressable after adoption
  render: () => (
    <Sample card>
      <p>a card body line</p>
      <Text as="p" id="peers-lan-warn" tone="warn">
        overlapping advertised LANs: gw-a and gw-b — longest prefix wins
      </Text>
    </Sample>
  ),
};

export const InlineMono: Story = {
  // the mono span inside prose (the mesh URL, the overlay IP)
  render: () => (
    <Sample>
      <p>
        overlay IP <Text as="b" tone="mono">10.64.0.7</Text>
      </p>
    </Sample>
  ),
};
