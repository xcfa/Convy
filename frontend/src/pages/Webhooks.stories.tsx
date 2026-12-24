import type { Meta, StoryObj } from "@storybook/react-vite";
import { mock } from "../mocks/browser";
import { failing, pending } from "../mocks/handlers";
import { inContent } from "../mocks/InContent";
import { Webhooks } from "./Webhooks";

const path = "/api/ui/webhooks";

const meta = { title: "Pages/Webhooks", component: Webhooks, decorators: [inContent] } satisfies Meta<typeof Webhooks>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Filled: Story = {};

export const Loading: Story = { parameters: mock({ handlers: [pending(path)] }) };

export const Empty: Story = {
  parameters: mock({
    data: (data) => {
      data.webhooks = [];
    },
  }),
};

export const Error: Story = { parameters: mock({ handlers: [failing(path, "The database is locked.")] }) };
