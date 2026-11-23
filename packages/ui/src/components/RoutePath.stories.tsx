import type { Meta, StoryObj } from "@storybook/react-vite";
import { RoutePath, type RouteHop } from "./RoutePath";
import { Sample } from "../story-support";

// The route trace's hop path (spec #300) in the five shapes a trace produces: ok (the row's exit node carried the flow),
// warn fallback (the row's node is offline — the tail picked another and the exit hop says so), problem (the engine sent
// the flow somewhere else than predicted), kernel-local (a leading "ip → local" row: the OS carved the flow off the
// tunnel, no exit hop) and mesh (a *.idnet name: the overlay itself, no exit hop), plus the live-progress shape.
const meta = { title: "ui/RoutePath", component: RoutePath } satisfies Meta<typeof RoutePath>;
export default meta;
type Story = StoryObj<typeof meta>;

const device: RouteHop = { kind: "device", label: "this device", status: "pass", detail: "udp transport · dns dns-forwarding" };
const dns: RouteHop = { kind: "dns", label: "forwarder https://cloudflare-dns.com/dns-query", status: "pass", detail: "www.netflix.com → 54.155.178.5" };

export const Ok: Story = {
  args: {
    hops: [
      device,
      dns,
      { kind: "layer", label: "tunnel", status: "pass", detail: "engine saw 14 out / 11 in" },
      { kind: "rule", label: "row #4 → office-gateway-frankfurt-primary-exit-node-01", status: "pass" },
      { kind: "exit", label: "office-gateway-frankfurt-primary-exit-node-01", status: "pass", detail: "as predicted (row #4)" },
      { kind: "destination", label: "www.netflix.com:443", status: "pass", detail: "HTTP 200 in 182 ms" },
    ],
  },
  render: (a) => <Sample><RoutePath {...a} /></Sample>,
};

export const WarnFallback: Story = {
  name: "Warn — fallback node",
  args: {
    hops: [
      device,
      { ...dns, detail: "www.pkobp.pl → 193.110.120.42" },
      { kind: "layer", label: "tunnel", status: "pass", detail: "engine saw 9 out / 8 in" },
      { kind: "rule", label: "row #14 → exit-warsaw-residential-fiber", status: "warn", detail: "skipped — node offline" },
      { kind: "exit", label: "office-gateway-frankfurt-primary-exit-node-01", status: "warn", detail: "fallback (tail: preferred gateway) — the row's node is offline" },
      { kind: "destination", label: "www.pkobp.pl:443", status: "pass", detail: "HTTP 301 in 240 ms" },
    ],
  },
  render: (a) => <Sample><RoutePath {...a} /></Sample>,
};

export const Problem: Story = {
  args: {
    hops: [
      device,
      { ...dns, label: "forwarder https://dns.example/dns-query", detail: "example.com → 203.0.113.10" },
      { kind: "layer", label: "tunnel", status: "pass", detail: "engine saw 4 out / 3 in" },
      { kind: "rule", label: "row #1 → frankfurt", status: "pass" },
      { kind: "exit", label: "amsterdam", status: "fail", detail: "predicted frankfurt, engine sent via amsterdam" },
      { kind: "destination", label: "example.com:443", status: "fail", detail: "no answer: connect timed out after 10000 ms" },
    ],
  },
  render: (a) => <Sample><RoutePath {...a} /></Sample>,
};

export const KernelLocal: Story = {
  name: "Kernel-local (off the tunnel)",
  args: {
    hops: [
      device,
      { kind: "dns", label: "literal address", status: "skip", detail: "192.168.1.20 needs no lookup" },
      { kind: "layer", label: "kernel-local", status: "pass", detail: "the OS routes it before the tunnel — engine saw nothing" },
      { kind: "rule", label: "row #1 → this device", status: "pass", detail: "ip 192.168.1.0/24 → local" },
      { kind: "destination", label: "192.168.1.20:80", status: "pass", detail: "HTTP 200 in 6 ms" },
    ],
  },
  render: (a) => <Sample><RoutePath {...a} /></Sample>,
};

export const Mesh: Story = {
  name: "Mesh (*.idnet)",
  args: {
    hops: [
      device,
      { kind: "dns", label: "mesh directory", status: "pass", detail: "home-nas.mesh.idnet → 10.77.0.3" },
      { kind: "layer", label: "mesh", status: "pass", detail: "overlay destination — straight to the peer, no exit node" },
      { kind: "destination", label: "home-nas.mesh.idnet:443", status: "pass", detail: "HTTP 200 in 21 ms" },
    ],
  },
  render: (a) => <Sample><RoutePath {...a} /></Sample>,
};

export const Running: Story = {
  name: "Live progress",
  args: {
    hops: [
      { kind: "resolve", label: "resolve the name", status: "pass" },
      { kind: "predict", label: "predict the route", status: "pass" },
      { kind: "request", label: "request the URL", status: "running" },
      { kind: "compare", label: "compare prediction and engine", status: "pending" },
    ],
  },
  render: (a) => <Sample><RoutePath {...a} /></Sample>,
};
