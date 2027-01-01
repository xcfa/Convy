import type { Meta, StoryObj } from "@storybook/react-vite";
import { mock } from "../mocks/browser";
import { secondsAgo } from "../mocks/data";
import { failing, pendingStream } from "../mocks/handlers";
import { inContent } from "../mocks/InContent";
import { Overview } from "./Overview";

const path = "/api/ui/status/stream";

const meta = { title: "Pages/Overview", component: Overview, decorators: [inContent] } satisfies Meta<typeof Overview>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Filled: Story = {};

export const Loading: Story = { parameters: mock({ handlers: [pendingStream(path)] }) };

/** Right after the first start: nothing configured, nothing done. */
export const Empty: Story = {
  parameters: mock({
    data: (data) => {
      data.jobs = [];
      data.status.downloaders = [];
      data.status.sources = [];
      data.status.storage = { checked_at: null, problems: [], unchecked: [] };
      data.status.sync = { ...data.status.sync, last_started_at: null, last_finished_at: null };
    },
  }),
};

export const Error: Story = { parameters: mock({ handlers: [failing(path, "The database is locked.")] }) };

export const FailedSync: Story = {
  name: "Failed sync",
  parameters: mock({
    data: (data) => {
      data.status.sync.last_error = "qBittorrent answered 403 Forbidden.";
    },
  }),
};

export const StorageProblems: Story = {
  name: "Storage problems",
  parameters: mock({
    data: (data) => {
      data.status.storage.problems = [
        "/data/downloads and /data/media/movies are on different file systems: hard links cannot be created.",
        "/data/media/music does not exist.",
      ];
    },
  }),
};

export const DownloaderUnreachable: Story = {
  name: "Downloader unreachable",
  parameters: mock({
    data: (data) => {
      data.status.downloaders[0] = {
        provider: "qbittorrent",
        protocol: "torrent",
        last_sync_at: secondsAgo(15 * 60),
        ok: false,
        items: null,
        processed: null,
        error: "Connection refused (qbittorrent.example.com:8080)",
      };
      data.status.storage.unchecked = ["qbittorrent"];
    },
  }),
};
