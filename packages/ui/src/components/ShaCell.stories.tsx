import { useState } from "react";
import type { Meta, StoryObj } from "@storybook/react-vite";
import { ShaCell } from "./ShaCell";
import { Sample } from "../story-support";

// The sha-256 table cell: 16-char mono prefix + "…" + the "copy the full sha-256" control, the one
// atom behind the admin releases/backups tables and the public downloads page (plan #92). Without
// `onCopied` the button flips to "copied" for 1500 ms (the CopyButton idiom); with it the page
// reports — the admin pages toast "sha-256 copied", a story-local line stands in for that toast
// here. Clipboard writes from the Storybook iframe may be blocked; the execCommand fallback fires
// the feedback too, so both paths are reviewable either way.
const SHA = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"; // sha-256 of "" — a real 64-char hash

const meta = {
  title: "ui/ShaCell",
  component: ShaCell,
} satisfies Meta<typeof ShaCell>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {
  // the public downloads page: the label flips itself, nothing else happens
  render: () => (
    <Sample>
      <ShaCell sha={SHA} />
    </Sample>
  ),
};

export const WithToastCallback: Story = {
  // the admin releases/backups tables: the button never flips, the page's callback reports the copy
  render: () => {
    function AdminDemo() {
      const [toast, setToast] = useState("");
      const fire = () => {
        setToast("sha-256 copied");
        setTimeout(() => setToast(""), 1500);
      };
      return (
        <Sample>
          <ShaCell sha={SHA} onCopied={fire} /> <span className="dim">{toast}</span>
        </Sample>
      );
    }
    return <AdminDemo />;
  },
};
