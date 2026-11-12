import type { Meta, StoryObj } from "@storybook/react-vite";
import { QrCode } from "./QrCode";
import { Sample } from "../story-support";

// The QR the 2FA enrolment and the join link render. The primitive draws it and owns the white scanning square;
// stories use the same kind of payload the pages encode (an otpauth URI, a join URL).
const meta = {
  title: "ui/QrCode",
  component: QrCode,
} satisfies Meta<typeof QrCode>;

export default meta;
type Story = StoryObj<typeof meta>;

export const AuthenticatorSetup: Story = {
  render: () => (
    <Sample>
      <QrCode
        value="otpauth://totp/idnet-server:admin?secret=DEMOBASE32SECRETDEMOBASE32SECRET22&issuer=idnet-server&period=30"
        label="authenticator setup code"
      />
    </Sample>
  ),
};

export const JoinLink: Story = {
  render: () => (
    <Sample>
      <QrCode value="https://mesh-control.example.com/join/9f3c1a77b2d4" label="join link" size={240} />
    </Sample>
  ),
};
