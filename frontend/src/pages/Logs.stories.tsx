import type { Meta, StoryObj } from "@storybook/react-vite";
import { mock } from "../mocks/browser";
import { failing, pendingStream } from "../mocks/handlers";
import { inContent } from "../mocks/InContent";
import { Logs } from "./Logs";

const path = "/api/ui/logs/stream";

const meta = {
  title: "Pages/Logs",
  component: Logs,
  decorators: [inContent],
  args: { job: "" },
} satisfies Meta<typeof Logs>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Filled: Story = {};

export const Loading: Story = { parameters: mock({ handlers: [pendingStream(path)] }) };

export const Empty: Story = {
  parameters: mock({
    data: (data) => {
      data.logs = [];
    },
  }),
};

export const Error: Story = { parameters: mock({ handlers: [failing(path, "The log is not available.")] }) };
