import { useEffect, useRef, useState } from "react";

export type EventSourceHandlers = Record<string, (event: MessageEvent<string>) => void>;

export interface UseEventSourceOptions {
  /** Named SSE event listeners (e.g. `{ log: ..., ready: ... }` or `{ status: ... }`). */
  handlers: EventSourceHandlers;
  /** Called whenever the underlying EventSource opens (including reconnects). */
  onOpen?: () => void;
  /** Called on non-401 connection errors. */
  onError?: (event: Event) => void;
}

export interface EventSourceState {
  error: string | undefined;
  connected: boolean;
}

/**
 * Connects to a Server-Sent Events endpoint with credentials, dispatches named events, and
 * probes `/api/ui/me` on error to detect expired OIDC sessions (401 -> `/auth/login`).
 * Pass `url = null` to disconnect without unmounting.
 */
export function useEventSource(url: string | null, options: UseEventSourceOptions): EventSourceState {
  const [connected, setConnected] = useState(false);
  const [error, setError] = useState<string>();

  const handlersRef = useRef(options.handlers);
  const onOpenRef = useRef(options.onOpen);
  const onErrorRef = useRef(options.onError);
  handlersRef.current = options.handlers;
  onOpenRef.current = options.onOpen;
  onErrorRef.current = options.onError;

  const eventNamesKey = Object.keys(options.handlers).sort().join("\0");

  useEffect(() => {
    if (!url) {
      setConnected(false);
      setError(undefined);
      return;
    }

    let closed = false;
    let probeInFlight = false;
    const probeAbort = new AbortController();

    setConnected(false);
    setError(undefined);

    const source = new EventSource(url, { withCredentials: true });
    const eventNames = eventNamesKey ? eventNamesKey.split("\0") : [];
    const listeners = eventNames.map((name) => {
      const listener = (event: Event) => {
        if (closed) return;
        setConnected(true);
        setError(undefined);
        handlersRef.current[name]?.(event as MessageEvent<string>);
      };
      source.addEventListener(name, listener);
      return [name, listener] as const;
    });

    source.onopen = () => {
      if (closed) return;
      setConnected(true);
      setError(undefined);
      onOpenRef.current?.();
    };

    source.onerror = (event) => {
      if (closed) return;
      setConnected(false);

      const fallbackMessage =
        source.readyState === EventSource.CLOSED
          ? "Could not connect to the live stream."
          : "Live connection lost; reconnecting…";

      if (probeInFlight) {
        setError((current) => current ?? fallbackMessage);
        onErrorRef.current?.(event);
        return;
      }

      probeInFlight = true;
      void fetch("/api/ui/me", {
        credentials: "same-origin",
        headers: { Accept: "application/json", "X-Convy-UI": "1" },
        signal: probeAbort.signal,
      })
        .then((response) => {
          if (closed) return;
          if (response.status === 401) {
            source.close();
            setError("Signing in again…");
            window.location.assign("/auth/login");
            return;
          }
          if (response.status === 403) {
            source.close();
            setError("Access denied.");
            onErrorRef.current?.(event);
            return;
          }
          setError(fallbackMessage);
          onErrorRef.current?.(event);
        })
        .catch(() => {
          if (closed) return;
          setError(fallbackMessage);
          onErrorRef.current?.(event);
        })
        .finally(() => {
          probeInFlight = false;
        });
    };

    return () => {
      closed = true;
      probeAbort.abort();
      for (const [name, listener] of listeners) {
        source.removeEventListener(name, listener);
      }
      source.close();
    };
  }, [url, eventNamesKey]);

  return { error, connected };
}
