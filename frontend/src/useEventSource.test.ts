import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, renderHook, waitFor } from "@testing-library/react";
import { useEventSource } from "./useEventSource";

class MockEventSource {
  static readonly CONNECTING = 0;
  static readonly OPEN = 1;
  static readonly CLOSED = 2;
  static instances: MockEventSource[] = [];

  readonly CONNECTING = MockEventSource.CONNECTING;
  readonly OPEN = MockEventSource.OPEN;
  readonly CLOSED = MockEventSource.CLOSED;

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

  emitOpen(): void {
    this.readyState = MockEventSource.OPEN;
    this.onopen?.(new Event("open"));
  }

  emitEvent(type: string, data: string): void {
    this.readyState = MockEventSource.OPEN;
    const event = new MessageEvent(type, { data });
    for (const listener of this.listeners.get(type) ?? []) {
      listener(event);
    }
  }

  emitError(readyState: number = MockEventSource.CONNECTING): void {
    this.readyState = readyState;
    this.onerror?.(new Event("error"));
  }
}

describe("useEventSource", () => {
  const fetchMock = vi.fn<typeof fetch>();
  const assignMock = vi.fn<(url: string | URL) => void>();
  let originalLocation: Location;

  beforeEach(() => {
    MockEventSource.instances = [];
    fetchMock.mockReset();
    assignMock.mockReset();
    vi.stubGlobal("EventSource", MockEventSource);
    vi.stubGlobal("fetch", fetchMock);
    originalLocation = window.location;
    Object.defineProperty(window, "location", {
      configurable: true,
      value: {
        ...originalLocation,
        assign: assignMock,
      },
    });
  });

  afterEach(() => {
    Object.defineProperty(window, "location", {
      configurable: true,
      value: originalLocation,
    });
    vi.unstubAllGlobals();
  });

  it("opens EventSource with credentials and dispatches named events", () => {
    const onOpen = vi.fn();
    const onStatus = vi.fn<(event: MessageEvent<string>) => void>();

    const { result } = renderHook(() =>
      useEventSource("/api/ui/status/stream", {
        handlers: { status: onStatus },
        onOpen,
      }),
    );

    expect(MockEventSource.instances).toHaveLength(1);
    const source = MockEventSource.instances[0];
    expect(source.url).toBe("/api/ui/status/stream");
    expect(source.withCredentials).toBe(true);
    expect(result.current.connected).toBe(false);

    act(() => {
      source.emitOpen();
    });
    expect(onOpen).toHaveBeenCalledTimes(1);
    expect(result.current.connected).toBe(true);
    expect(result.current.error).toBeUndefined();

    act(() => {
      source.emitEvent("status", '{"ok":true}');
    });
    expect(onStatus).toHaveBeenCalledTimes(1);
    expect(onStatus.mock.calls[0][0].data).toBe('{"ok":true}');
  });

  it("probes /api/ui/me on error and redirects to /auth/login on 401", async () => {
    fetchMock.mockResolvedValue(new Response(null, { status: 401 }));
    const onError = vi.fn();

    const { result } = renderHook(() =>
      useEventSource("/api/ui/logs/stream", {
        handlers: { log: vi.fn() },
        onError,
      }),
    );

    const source = MockEventSource.instances[0];
    act(() => {
      source.emitError(MockEventSource.CONNECTING);
    });

    await waitFor(() => {
      expect(assignMock).toHaveBeenCalledWith("/auth/login");
    });

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/ui/me",
      expect.objectContaining({
        credentials: "same-origin",
        headers: { Accept: "application/json", "X-Convy-UI": "1" },
      }),
    );
    expect(source.closed).toBe(true);
    expect(result.current.connected).toBe(false);
    expect(result.current.error).toBe("Signing in again…");
    expect(onError).not.toHaveBeenCalled();
  });

  it("closes the stream and reports Access denied on 403 probe", async () => {
    fetchMock.mockResolvedValue(new Response(null, { status: 403 }));
    const onError = vi.fn();

    const { result } = renderHook(() =>
      useEventSource("/api/ui/logs/stream", {
        handlers: { log: vi.fn() },
        onError,
      }),
    );

    const source = MockEventSource.instances[0];
    act(() => {
      source.emitError(MockEventSource.CONNECTING);
    });

    await waitFor(() => {
      expect(result.current.error).toBe("Access denied.");
    });

    expect(source.closed).toBe(true);
    expect(assignMock).not.toHaveBeenCalled();
    expect(onError).toHaveBeenCalledTimes(1);
  });

  it("reports reconnecting or closed fallback error on network failure during probe", async () => {
    fetchMock.mockRejectedValueOnce(new TypeError("Failed to fetch"));
    const onError = vi.fn();

    const { result } = renderHook(() =>
      useEventSource("/api/ui/logs/stream", {
        handlers: { log: vi.fn() },
        onError,
      }),
    );

    const source = MockEventSource.instances[0];
    act(() => {
      source.emitError(MockEventSource.CONNECTING);
    });

    await waitFor(() => {
      expect(result.current.error).toBe("Live connection lost; reconnecting…");
    });
    expect(source.closed).toBe(false);
    expect(onError).toHaveBeenCalledTimes(1);

    fetchMock.mockResolvedValueOnce(new Response("{}", { status: 200 }));
    act(() => {
      source.emitError(MockEventSource.CLOSED);
    });

    await waitFor(() => {
      expect(result.current.error).toBe("Could not connect to the live stream.");
    });
    expect(onError).toHaveBeenCalledTimes(2);
  });

  it("does not connect when url is null and closes on url -> null or unmount", () => {
    const { result, rerender, unmount } = renderHook(
      ({ url }: { url: string | null }) =>
        useEventSource(url, {
          handlers: { status: vi.fn() },
        }),
      { initialProps: { url: null as string | null } },
    );

    expect(MockEventSource.instances).toHaveLength(0);
    expect(result.current.connected).toBe(false);
    expect(result.current.error).toBeUndefined();

    rerender({ url: "/api/ui/status/stream" });
    expect(MockEventSource.instances).toHaveLength(1);
    const first = MockEventSource.instances[0];

    rerender({ url: null });
    expect(first.closed).toBe(true);
    expect(result.current.connected).toBe(false);

    rerender({ url: "/api/ui/status/stream" });
    expect(MockEventSource.instances).toHaveLength(2);
    const second = MockEventSource.instances[1];

    unmount();
    expect(second.closed).toBe(true);
  });
});
