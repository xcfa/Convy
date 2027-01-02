import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError, api } from "./api";

describe("api", () => {
  const fetchMock = vi.fn<typeof fetch>();
  const assignMock = vi.fn<(url: string | URL) => void>();
  let originalLocation: Location;

  beforeEach(() => {
    fetchMock.mockReset();
    assignMock.mockReset();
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

  it("sends X-Convy-UI and Accept headers with same-origin credentials", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ name: "alice", groups: ["admins"], auth: "oidc" }), {
        status: 200,
        headers: { "Content-Type": "application/json" },
      }),
    );

    const me = await api.me();

    expect(me).toEqual({ name: "alice", groups: ["admins"], auth: "oidc" });
    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [path, init] = fetchMock.mock.calls[0];
    expect(path).toBe("/api/ui/me");
    expect(init?.credentials).toBe("same-origin");
    expect(init?.headers).toEqual({
      Accept: "application/json",
      "X-Convy-UI": "1",
    });
  });

  it("handles empty response bodies for action requests like sync", async () => {
    fetchMock.mockResolvedValue(new Response(null, { status: 202 }));

    const result = await api.sync();

    expect(result).toBeUndefined();
    const [path, init] = fetchMock.mock.calls[0];
    expect(path).toBe("/api/ui/sync");
    expect(init?.method).toBe("POST");
    expect(init?.headers).toEqual({
      Accept: "application/json",
      "X-Convy-UI": "1",
    });
  });

  it("builds logs query strings omitting empty values while keeping numeric zero", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ entries: [], last_seq: 0 }), {
        status: 200,
        headers: { "Content-Type": "application/json" },
      }),
    );

    await api.logs(0, "Warning", "", "", 250);

    expect(fetchMock.mock.calls[0][0]).toBe("/api/ui/logs?after=0&level=Warning&limit=250");
    expect(api.logsStreamUrl(0, "Error", "boom", "job-1", 500)).toBe(
      "/api/ui/logs/stream?after=0&level=Error&q=boom&job=job-1&limit=500",
    );
  });

  it("parses RFC 7807 ProblemDetails detail, then title, then error, then status fallback", async () => {
    async function expectApiError(promise: Promise<unknown>, status: number, message: string) {
      let caught: unknown;
      try {
        await promise;
      } catch (error) {
        caught = error;
      }
      expect(caught).toBeInstanceOf(ApiError);
      expect((caught as ApiError).status).toBe(status);
      expect((caught as ApiError).message).toBe(message);
    }

    fetchMock.mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          title: "Bad Request",
          detail: "The webhook URL must use https.",
          error: "legacy_error",
        }),
        { status: 400, statusText: "Bad Request" },
      ),
    );
    await expectApiError(api.status(), 400, "The webhook URL must use https.");

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ title: "Conflict detected", error: "legacy_error" }), {
        status: 409,
        statusText: "Conflict",
      }),
    );
    await expectApiError(api.status(), 409, "Conflict detected");

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "Upstream unavailable" }), {
        status: 502,
        statusText: "Bad Gateway",
      }),
    );
    await expectApiError(api.status(), 502, "Upstream unavailable");

    fetchMock.mockResolvedValueOnce(
      new Response("plain text failure", {
        status: 500,
        statusText: "Internal Server Error",
      }),
    );
    await expectApiError(api.status(), 500, "500 Internal Server Error");
  });

  it("redirects to /auth/login and throws ApiError(401) on 401 responses", async () => {
    fetchMock.mockResolvedValue(new Response(null, { status: 401, statusText: "Unauthorized" }));

    let caught: unknown;
    try {
      await api.me();
    } catch (error) {
      caught = error;
    }

    expect(assignMock).toHaveBeenCalledTimes(1);
    expect(assignMock).toHaveBeenCalledWith("/auth/login");
    expect(caught).toBeInstanceOf(ApiError);
    expect((caught as ApiError).status).toBe(401);
    expect((caught as ApiError).message).toBe("Signing in again…");
  });
});
