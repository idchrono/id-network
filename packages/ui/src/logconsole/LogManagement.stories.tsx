import type { Meta, StoryObj } from "@storybook/react-vite";
import { LogManagement } from "./LogManagement";

// The shared log-management strip (plan #42, in the kit since plan #66 P6) on a scripted host:
// kit Button actions, the kit Select level bar with its kit Badge source (+ the startup-override
// warning), the .log/.gz downloads of the committed filters, and "clean older than 7 days" behind
// the kit Confirm dialog — click it here: the preview answers with doomed rows, the dialog starts
// focused on cancel, and confirm POSTs the (stubbed) clean. Check both toolbar themes.
const meta = {
  title: "ui/LogManagement",
  component: LogManagement,
  args: {
    apiJson: (async <T,>(path: string, init?: { method?: string; body?: string }): Promise<T> => {
      if (path.startsWith("/api/logs/level")) {
        if (init?.method === "PUT") {
          const { level } = JSON.parse(init.body ?? "{}") as { level?: string };
          return { level: level ?? "info", source: "settings" } as T;
        }
        return { level: "info", source: "settings" } as T;
      }
      if (path.startsWith("/api/logs/clean")) return { deleted: 42 } as T;
      // clean preview: two doomed lines, oldest first
      return {
        entries: [
          { tsUtc: "2026-09-12T02:11:04.000Z", level: "info", message: "boot" },
          { tsUtc: "2026-09-20T21:40:19.000Z", level: "warn", message: "packet storm seen, dropping" },
        ],
      } as T;
    }),
    fetchBlob: (async (): Promise<Response> => new Response("log file contents", { headers: { "Content-Type": "text/plain" } })),
    toast: (msg: string, isError?: boolean): void => {
      console.info("[LogManagement toast]", isError ? "error" : "ok", msg);
    },
    hostLabel: "server",
    logFilePrefix: "server-logs",
    archiveFilePrefix: "logs",
  },
} satisfies Meta<typeof LogManagement>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Settings: Story = {};

export const StartupOverride: Story = {
  // source flag/env: the warning says the override wins again at the next restart
  args: {
    apiJson: (async <T,>(path: string): Promise<T> =>
      (path.startsWith("/api/logs/level") ? { level: "warn", source: "flag" } : { entries: [] }) as T),
  },
};

export const LevelUnknown: Story = {
  // an old host without the route: the read fails and the bar stays hidden rather than lying
  args: {
    apiJson: (async <T,>(path: string): Promise<T> => {
      if (path.startsWith("/api/logs/level")) throw new Error("no such route");
      return { entries: [] } as T;
    }),
  },
};
