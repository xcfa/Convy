import type { Meta, StoryObj } from "@storybook/react-vite";
import { mock } from "../mocks/browser";
import { failing, pending } from "../mocks/handlers";
import { inContent } from "../mocks/InContent";
import { Data } from "./Data";

const path = "/api/ui/data";

const meta = {
  title: "Pages/Database",
  component: Data,
  decorators: [inContent],
  args: { table: null },
} satisfies Meta<typeof Data>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Filled: Story = {};

export const Loading: Story = { parameters: mock({ handlers: [pending(path)] }) };

/** A table without rows. With no tables at all the page would show "Loading…" forever. */
export const Empty: Story = {
  args: { table: "SearchResults" },
  parameters: mock({
    data: (data) => {
      for (const table of data.tables) {
        if (table.name === "SearchResults") table.rows = [];
      }
    },
  }),
};

export const Error: Story = { parameters: mock({ handlers: [failing(path, "The database is locked.")] }) };
