import type { Meta, StoryObj } from "@storybook/react-vite";
import { mock } from "../mocks/browser";
import { failing, pending } from "../mocks/handlers";
import { inContent } from "../mocks/InContent";
import { About } from "./About";

const path = "/api/ui/about";

const meta = { title: "Pages/About", component: About, decorators: [inContent] } satisfies Meta<typeof About>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Filled: Story = {};

export const Loading: Story = { parameters: mock({ handlers: [pending(path)] }) };

/** Nothing configured: no sources, no settings, no proxy. */
export const Empty: Story = {
  parameters: mock({
    data: (data) => {
      data.about.downloaders = [];
      data.about.search_sources = [];
      data.about.search_warnings = [];
      data.about.settings = [];
      data.about.proxy = { http: null, https: null, no_proxy: null, no_proxy_ignored: [] };
    },
  }),
};

export const Error: Story = { parameters: mock({ handlers: [failing(path, "The configuration cannot be read.")] }) };

export const ListingSources: Story = {
  name: "Sources still being listed",
  parameters: mock({
    data: (data) => {
      data.about.search_sources = null;
      data.about.search_warnings = [];
    },
  }),
};
