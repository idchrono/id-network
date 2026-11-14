// The port-forwarding pure helpers (plan port-forwarding task 05): client-side validation mirroring the API's error
// messages exactly, and the "→ target" cell formatting. Pure functions only — the existing suite tests helpers
// standalone (see utils.test.ts), no DOM harness.
import { describe, expect, it } from "vitest";
import { fmtForwardTarget, validateForwardIp, validateForwardPort, validatePortForward } from "../utils";

describe("validateForwardPort", () => {
  it("requires a value", () => {
    expect(validateForwardPort("", "listen port")).toBe("listen port is required");
    expect(validateForwardPort("   ", "target port")).toBe("target port is required");
  });

  it("rejects non-integers and out-of-range values with the API's words", () => {
    expect(validateForwardPort("0", "listen port")).toBe("listen port must be in 1-65535");
    expect(validateForwardPort("65536", "listen port")).toBe("listen port must be in 1-65535");
    expect(validateForwardPort("-1", "target port")).toBe("target port must be in 1-65535");
    expect(validateForwardPort("80.5", "target port")).toBe("target port must be in 1-65535");
    expect(validateForwardPort("abc", "listen port")).toBe("listen port must be in 1-65535");
  });

  it("accepts trimmed values in 1..65535", () => {
    expect(validateForwardPort(" 8080 ", "listen port")).toBe("");
    expect(validateForwardPort("65535", "target port")).toBe("");
    expect(validateForwardPort("1", "target port")).toBe("");
  });
});

describe("validateForwardIp", () => {
  it("requires a value", () => {
    expect(validateForwardIp("")).toBe("target ip is required");
  });

  it("rejects non-IPv4 shapes with the API's words", () => {
    expect(validateForwardIp("example.com")).toBe("target IP must be IPv4");
    expect(validateForwardIp("::1")).toBe("target IP must be IPv4");
    expect(validateForwardIp("192.168.1")).toBe("target IP must be IPv4");
    expect(validateForwardIp("192.168.1.256")).toBe("target IP must be IPv4");
    expect(validateForwardIp("192.168.1.5.6")).toBe("target IP must be IPv4");
  });

  it("accepts a dotted quad with octets 0..255", () => {
    expect(validateForwardIp("192.168.1.50")).toBe("");
    expect(validateForwardIp("0.0.0.0")).toBe("");
    expect(validateForwardIp(" 10.0.0.1 ")).toBe("");
    expect(validateForwardIp("127.0.0.1")).toBe(""); // issue #191: a local-only service (the client web UI) is a valid target
  });
});

describe("validatePortForward", () => {
  it("reports the first invalid field in order: listen, ip, target port", () => {
    expect(validatePortForward({ listenPort: "0", targetIp: "x", targetPort: "y" })).toBe("listen port must be in 1-65535");
    expect(validatePortForward({ listenPort: "80", targetIp: "x", targetPort: "y" })).toBe("target IP must be IPv4");
    expect(validatePortForward({ listenPort: "80", targetIp: "192.168.1.50", targetPort: "y" })).toBe("target port must be in 1-65535");
  });

  it("is empty for a fully valid draft", () => {
    expect(validatePortForward({ listenPort: "8080", targetIp: "192.168.1.50", targetPort: "80" })).toBe("");
  });

  it("is empty for a loopback-target draft — the client web UI recipe", () => {
    expect(validatePortForward({ listenPort: "8788", targetIp: "127.0.0.1", targetPort: "8788" })).toBe("");
  });
});

describe("fmtForwardTarget", () => {
  it("renders host:port", () => {
    expect(fmtForwardTarget({ targetIp: "192.168.1.50", targetPort: 22 })).toBe("192.168.1.50:22");
  });
});
