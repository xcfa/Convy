import type { Meta, StoryObj } from "@storybook/react-vite";
import { App } from "./App";
import { mock } from "./mocks/browser";
import { href, type TabId } from "./route";

/** The app reads its tab from the hash: set it for the story and put the old one back afterwards. */
function onTab(tab: TabId) {
  return () => {
    const before = window.location.hash;
    const show = (hash: string) =>
      window.history.replaceState(window.history.state, "", window.location.pathname + window.location.search + hash);
    show(href(tab));
    return () => show(before);
  };
}

const meta = { title: "App", component: App } satisfies Meta<typeof App>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Overview: Story = { beforeEach: onTab("overview") };
export const Jobs: Story = { beforeEach: onTab("jobs") };
export const Logs: Story = { beforeEach: onTab("logs") };
export const Sources: Story = { beforeEach: onTab("sources") };
export const Database: Story = { beforeEach: onTab("data") };
export const Webhooks: Story = { beforeEach: onTab("webhooks") };
export const Rules: Story = { beforeEach: onTab("rules") };
export const About: Story = { beforeEach: onTab("about") };

export const BotCheckOffered: Story = {
  name: "Bot check offered",
  beforeEach: onTab("overview"),
  parameters: mock({
    data: (data) => {
      data.botCheck.offered = true;
    },
  }),
};
