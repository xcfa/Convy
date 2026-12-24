// The fake sockets of the bot checks (src/challenges/protocol.ts): the tab's solver socket and the page of one check.
// MSW runs every handler that matches a socket, not only the first: a story picks the behaviour with `botCheck` in the
// data instead of adding a handler.

import { ws } from "msw/ws";
import { CLOSE_UNAVAILABLE, type InputEvent, type ScreenMessage, type SolverMessage } from "../challenges/protocol";
import { challengeOffer } from "./data";
import { store } from "./store";

const solver = ws.link("/api/ui/captcha/solvers/connect");
const screen = ws.link("/api/ui/captcha/challenges/:id/screen");

type ScreenClient = Parameters<Parameters<typeof screen.addEventListener>[1]>[0]["client"];

const text = (message: SolverMessage | ScreenMessage) => JSON.stringify(message);

const page = { width: 960, height: 600 };

/** One frame of the page of the check: a box to click and a clock, so that the picture is seen to be live. */
function drawPage(clicked: { x: number; y: number } | null): Promise<Blob | null> {
  const canvas = document.createElement("canvas");
  canvas.width = page.width;
  canvas.height = page.height;
  const context = canvas.getContext("2d")!;
  context.fillStyle = "#ffffff";
  context.fillRect(0, 0, page.width, page.height);
  context.fillStyle = "#1c2230";
  context.font = "28px sans-serif";
  context.fillText("Checking that you are not a robot", 80, 120);
  context.font = "18px sans-serif";
  context.fillText(new Date().toLocaleTimeString(), 80, 160);
  context.strokeStyle = "#667085";
  context.lineWidth = 2;
  context.strokeRect(80, 220, 380, 90);
  context.strokeRect(104, 248, 34, 34);
  context.font = "20px sans-serif";
  context.fillText("I am a person", 160, 272);
  if (clicked) {
    context.fillStyle = "#2f5bd3";
    context.beginPath();
    context.arc(clicked.x, clicked.y, 9, 0, 2 * Math.PI);
    context.fill();
  }
  return new Promise((resolve) => canvas.toBlob(resolve, "image/jpeg", 0.85));
}

/**
 * The page of the check, live: a click leaves a mark, "Done" passes the check. After `closed` the socket stays open
 * until the window leaves it: a `close` right after a `send` would overtake the message.
 */
function showLive(client: ScreenClient, id: string) {
  let clicked: { x: number; y: number } | null = null;
  let open = true;

  async function frame() {
    const picture = await drawPage(clicked);
    if (open && picture) client.send(picture);
  }

  client.send(text({ type: "hello", ...challengeOffer(), challengeId: id, ...page, needsDone: true, control: true }));
  void frame();
  const timer = setInterval(() => void frame(), 1000);
  const stop = () => {
    open = false;
    clearInterval(timer);
  };
  client.addEventListener("close", stop);
  client.addEventListener("message", (event) => {
    const message = JSON.parse(String(event.data)) as { type: string; event?: InputEvent };
    if (message.type === "done") {
      stop();
      client.send(text({ type: "closed", state: "solved" }));
    } else if (message.event?.type === "down") {
      clicked = { x: message.event.x, y: message.event.y };
      void frame();
    }
  });
}

export const socketHandlers = [
  solver.addEventListener("connection", ({ client }) => {
    client.send(text({ type: "ready", id: "s_1", priority: 0 }));
    if (store.data.botCheck.offered) client.send(text({ type: "offer", ...challengeOffer() }));
  }),

  screen.addEventListener("connection", ({ client, params }) => {
    switch (store.data.botCheck.screen) {
      case "live":
        showLive(client, String(params.id));
        break;
      case "waiting":
        client.send(text({ type: "waiting" }));
        break;
      case "failed":
        client.send(text({ type: "closed", state: "failed", message: "the site refused the answer" }));
        break;
      case "unavailable":
        client.close(CLOSE_UNAVAILABLE);
        break;
    }
  }),
];
