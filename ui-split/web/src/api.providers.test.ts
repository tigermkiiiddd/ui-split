import { afterEach, describe, expect, it, vi } from "vitest";

describe("fetchProviders cache", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.resetModules();
  });

  it("coalesces callers and keeps provider data across node remounts", async () => {
    const fetchMock = vi.fn(async () =>
      new Response(JSON.stringify({ providers: [], adapters: { image: [], imageTask: [], video: [], text: [] } }), {
        status: 200,
        headers: { "content-type": "application/json" },
      })
    );
    vi.stubGlobal("fetch", fetchMock);
    const { fetchProviders } = await import("./api");

    const [a, b] = await Promise.all([fetchProviders(), fetchProviders()]);
    const c = await fetchProviders();

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(a).toBe(b);
    expect(b).toBe(c);
  });

  it("reloads only after explicit invalidation", async () => {
    const fetchMock = vi.fn(async () =>
      new Response(JSON.stringify({ providers: [] }), {
        status: 200,
        headers: { "content-type": "application/json" },
      })
    );
    vi.stubGlobal("fetch", fetchMock);
    const { fetchProviders, invalidateProvidersCache } = await import("./api");

    await fetchProviders();
    invalidateProvidersCache();
    await fetchProviders();

    expect(fetchMock).toHaveBeenCalledTimes(2);
  });
});
