import type { Meta, StoryObj } from "@storybook/react-vite";
import { mock } from "../mocks/browser";
import type { MockData } from "../mocks/data";
import { ChallengeWindow } from "./ChallengeWindow";

const meta = {
  title: "Bot check window",
  component: ChallengeWindow,
  args: { id: "c_1", domain: "gallery.example.com", onClose: () => undefined },
} satisfies Meta<typeof ChallengeWindow>;

export default meta;
type Story = StoryObj<typeof meta>;

function screen(behaviour: MockData["botCheck"]["screen"]) {
  return mock({
    data: (data) => {
      data.botCheck.screen = behaviour;
    },
  });
}

export const Waiting: Story = { parameters: screen("waiting") };

/** A click leaves a mark on the picture; "Done" passes the check. */
export const Live: Story = { name: "Live picture", parameters: screen("live") };

export const Failed: Story = { parameters: screen("failed") };

export const Unavailable: Story = { name: "Service unavailable", parameters: screen("unavailable") };
