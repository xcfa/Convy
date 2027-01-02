import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import type { UiStatus } from "../api";
import { Overview } from "./Overview";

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

function makeStatus(overrides: Partial<UiStatus> = {}): UiStatus {
  return {
    version: "1.2.3",
    started_at: "2027-01-01T10:00:00Z",
    now: "2027-01-01T12:00:00Z",
    sync: {
      auto_sync: true,
      interval_seconds: 300,
      running: false,
      last_started_at: "2027-01-01T11:55:00Z",
      last_finished_at: "2027-01-01T11:56:00Z",
      last_error: null,
    },
    downloaders: [
      {
        provider: "qbittorrent",
        protocol: "torrent",
        last_sync_at: "2027-01-01T11:56:00Z",
        ok: true,
        items: 12,
        processed: 4,
        error: null,
      },
    ],
    sources: [
      {
        id: "prowlarr",
        name: "Prowlarr",
        protocol: "torrent",
        status: "ok",
        message: null,
      },
    ],
    storage: {
      checked_at: "2027-01-01T11:56:00Z",
      problems: [],
      unchecked: [],
    },
    jobs: {
      completed: 3,
      downloading: 1,
    },
    mcp_enabled: true,
    ...overrides,
  };
}

describe("Overview", () => {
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

  it("renders SSE status cards after initial loading state", () => {
    render(<Overview />);

    expect(screen.getByText("Loading…")).toBeTruthy();
    expect(MockEventSource.instances).toHaveLength(1);
    expect(MockEventSource.instances[0].url).toBe("/api/ui/status/stream");

    act(() => {
      MockEventSource.instances[0].emitEvent("status", JSON.stringify(makeStatus()));
    });

    expect(screen.queryByText("Loading…")).toBeNull();
    expect(screen.getByText("1.2.3")).toBeTruthy();
    expect(screen.getByText("enabled")).toBeTruthy();
    expect(screen.getByText("hard links can be created")).toBeTruthy();
    expect(screen.getByText("qbittorrent")).toBeTruthy();
    expect(screen.getByText("Prowlarr")).toBeTruthy();
    expect(screen.getByText("downloading")).toBeTruthy();
    expect(screen.getByText("completed")).toBeTruthy();
  });

  it("preserves explicit nulls: d.ok === null shows waiting and status.sources === null shows Listing the sources…", () => {
    render(<Overview />);

    const statusWithNulls = makeStatus({
      downloaders: [
        {
          provider: "slskd",
          protocol: "soulseek",
          last_sync_at: null,
          ok: null,
          items: null,
          processed: null,
          error: null,
        },
      ],
      sources: null,
      storage: {
        checked_at: null,
        problems: [],
        unchecked: [],
      },
      jobs: {},
      mcp_enabled: false,
    });

    act(() => {
      MockEventSource.instances[0].emitEvent("status", JSON.stringify(statusWithNulls));
    });

    expect(screen.getByText("waiting")).toBeTruthy();
    expect(screen.getByText("Listing the sources…")).toBeTruthy();
    expect(screen.getByText("Not checked yet.")).toBeTruthy();
    expect(screen.getByText("No jobs yet. The agent starts them through MCP.")).toBeTruthy();
    expect(screen.getByText("off")).toBeTruthy();
  });

  it("triggers POST /api/ui/sync when clicking Sync now and displays confirmation", async () => {
    fetchMock.mockResolvedValueOnce(new Response(null, { status: 202 }));

    render(<Overview />);
    act(() => {
      MockEventSource.instances[0].emitEvent("status", JSON.stringify(makeStatus()));
    });

    fireEvent.click(screen.getByRole("button", { name: "Sync now" }));

    await waitFor(() => {
      expect(screen.getByText("Sync queued.")).toBeTruthy();
    });
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/ui/sync",
      expect.objectContaining({
        method: "POST",
        credentials: "same-origin",
        headers: {
          Accept: "application/json",
          "X-Convy-UI": "1",
        },
      }),
    );

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ detail: "Sync is already queued" }), {
        status: 409,
        statusText: "Conflict",
      }),
    );
    fireEvent.click(screen.getByRole("button", { name: "Sync now" }));

    await waitFor(() => {
      expect(screen.getByText("Sync is already queued")).toBeTruthy();
    });
  });
});
