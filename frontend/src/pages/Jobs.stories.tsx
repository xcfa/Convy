import type { Meta, StoryObj } from "@storybook/react-vite";
import { mock } from "../mocks/browser";
import { failing, pending } from "../mocks/handlers";
import { inContent } from "../mocks/InContent";
import { Jobs } from "./Jobs";

const path = "/api/ui/jobs";

const meta = {
  title: "Pages/Jobs",
  component: Jobs,
  decorators: [inContent],
  args: { status: "" },
} satisfies Meta<typeof Jobs>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Filled: Story = {};

export const Loading: Story = { parameters: mock({ handlers: [pending(path)] }) };

export const Empty: Story = {
  parameters: mock({
    data: (data) => {
      data.jobs = [];
    },
  }),
};

export const Error: Story = { parameters: mock({ handlers: [failing(path, "The database is locked.")] }) };

export const SeveralReleases: Story = {
  name: "Several releases",
  parameters: mock({
    data: (data) => {
      data.jobs = data.jobs.filter((j) => j.releases);
    },
  }),
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole("button", { name: /releases/ }));
  },
};

export const HandedOff: Story = {
  name: "Handed off with an instruction",
  parameters: mock({
    data: (data) => {
      data.jobs = data.jobs.filter((j) => j.instruction);
    },
  }),
};
