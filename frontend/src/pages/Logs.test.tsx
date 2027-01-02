import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import type { LogEntry } from "../api";
import { Logs } from "./Logs";

class MockEventSource {
  static readonly CONNECTING = 0;
  static readonly OPEN = 1;
  static readonly CLOSED = 2;
  static instances: MockEventSource[] = [];

  readonly url: string;
  readonly withCredentials: boolean;
  readyState: number = MockEventSource.CONNECTING;
  onopen: ((event: Event) => void) | null = null;
  onerror: ((event: Event) => void) | null = null;
  closed = false;

  private readonly listeners = new Map<string, Set<EventListener>>();

  constructor(url: string | URL, init?: EventSourceInit) {
    this.url = String(url);
    this.withCredentials = Boolean(init?.withCredentials);
    MockEventSource.instances.push(this);
  }

  addEventListener(type: string, listener: EventListener): void {
    let set = this.listeners.get(type);
    if (!set) {
      set = new Set();
      this.listeners.set(type, set);
    }
    set.add(listener);
  }

  removeEventListener(type: string, listener: EventListener): void {
    this.listeners.get(type)?.delete(listener);
  }

  close(): void {
    this.closed = true;
    this.readyState = MockEventSource.CLOSED;
  }

  emitEvent(type: string, data: string): void {
    this.readyState = MockEventSource.OPEN;
    const event = new MessageEvent(type, { data });
    for (const listener of this.listeners.get(type) ?? []) {
      listener(event);
    }
  }
}

function makeLogEntry(overrides: Partial<LogEntry> = {}): LogEntry {
  return {
    seq: 1,
    time: "2027-01-01T12:00:00Z",
    level: "Information",
    category: "Convy.Services.Sync.SyncCycleService",
    message: "Sync cycle completed",
    exception: null,
    job_id: null,
    properties: null,
    ...overrides,
  };
}

describe("Logs", () => {
  const fetchMock = vi.fn<typeof fetch>();

  beforeEach(() => {
    MockEventSource.instances = [];
    fetchMock.mockReset();
    vi.stubGlobal("EventSource", MockEventSource);
    vi.stubGlobal("fetch", fetchMock);
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("shows Loading before ready and No entries match after an empty ready event", () => {
    render(<Logs job="" />);

    expect(screen.getByText("Loading…")).toBeTruthy();
    expect(MockEventSource.instances).toHaveLength(1);

    act(() => {
      MockEventSource.instances[0].emitEvent("ready", JSON.stringify({ last_seq: 0 }));
    });

    expect(screen.queryByText("Loading…")).toBeNull();
    expect(screen.getByText("No entries match.")).toBeTruthy();
  });

  it("renders SSE snapshot and live log entries and deduplicates by seq", () => {
    render(<Logs job="" />);
    const source = MockEventSource.instances[0];

    act(() => {
      source.emitEvent("log", JSON.stringify(makeLogEntry({ seq: 10, message: "First snapshot line" })));
      source.emitEvent("ready", JSON.stringify({ last_seq: 10 }));
      source.emitEvent(
        "log",
        JSON.stringify(
          makeLogEntry({
            seq: 10,
            message: "Duplicate seq should be ignored",
          }),
        ),
      );
      source.emitEvent(
        "log",
        JSON.stringify(
          makeLogEntry({
            seq: 11,
            level: "Error",
            category: "Convy.Services.Webhooks.WebhookDispatchWorker",
            message: "Webhook delivery failed",
            exception: "System.Net.Http.HttpRequestException: 503",
            job_id: "job-42",
          }),
        ),
      );
    });

    expect(screen.getByText("First snapshot line")).toBeTruthy();
    expect(screen.queryByText("Duplicate seq should be ignored")).toBeNull();
    expect(screen.getByText("Webhook delivery failed")).toBeTruthy();
    expect(screen.getByText("SyncCycleService")).toBeTruthy();
    expect(screen.getByText("WebhookDispatchWorker")).toBeTruthy();
    expect(screen.getByText("System.Net.Http.HttpRequestException: 503")).toBeTruthy();
    expect(screen.getByText(/2 lines · Convy keeps the last 5000 entries/)).toBeTruthy();
  });

  it("pauses SSE when Follow is unchecked and resumes from lastSeq when re-checked", () => {
    render(<Logs job="" />);
    const first = MockEventSource.instances[0];

    act(() => {
      first.emitEvent("log", JSON.stringify(makeLogEntry({ seq: 42, message: "Before pause" })));
      first.emitEvent("ready", JSON.stringify({ last_seq: 42 }));
    });

    const followCheckbox = screen.getByLabelText("Follow") as HTMLInputElement;
    expect(followCheckbox.checked).toBe(true);

    fireEvent.click(followCheckbox);
    expect(followCheckbox.checked).toBe(false);
    expect(first.closed).toBe(true);

    fireEvent.click(followCheckbox);
    expect(followCheckbox.checked).toBe(true);
    expect(MockEventSource.instances).toHaveLength(2);
    expect(MockEventSource.instances[1].url).toContain("after=42");
  });

  it("reconnects with reset cursor on filter change and fetches one-shot when paused", async () => {
    render(<Logs job="" />);
    const initial = MockEventSource.instances[0];

    act(() => {
      initial.emitEvent("log", JSON.stringify(makeLogEntry({ seq: 5, message: "Info line" })));
      initial.emitEvent("ready", JSON.stringify({ last_seq: 5 }));
    });

    const levelSelect = screen.getByLabelText("Level") as HTMLSelectElement;
    fireEvent.change(levelSelect, { target: { value: "Warning" } });

    expect(initial.closed).toBe(true);
    expect(MockEventSource.instances).toHaveLength(2);
    expect(MockEventSource.instances[1].url).toContain("level=Warning");
    expect(MockEventSource.instances[1].url).toContain("after=0");
    expect(screen.queryByText("Info line")).toBeNull();

    // Pause following, then change level again -> should use one-shot api.logs() fetch.
    fireEvent.click(screen.getByLabelText("Follow"));
    fetchMock.mockResolvedValue(
      new Response(
        JSON.stringify({
          entries: [makeLogEntry({ seq: 99, level: "Error", message: "Fetched error line" })],
          last_seq: 99,
        }),
        { status: 200, headers: { "Content-Type": "application/json" } },
      ),
    );

    fireEvent.change(levelSelect, { target: { value: "Error" } });

    await waitFor(() => {
      expect(screen.getByText("Fetched error line")).toBeTruthy();
    });
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/ui/logs?after=0&level=Error&limit=500",
      expect.objectContaining({
        credentials: "same-origin",
      }),
    );
  });
});
