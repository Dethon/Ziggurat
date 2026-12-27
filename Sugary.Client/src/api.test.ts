import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { api, ApiError, type EstimateInput } from "./api";

const dose = { takenAt: "2026-11-05T09:00:00Z", units: 4, kind: "rapid" as const, note: null, mealIds: [] };
const MINUTES = 5 * 60_000;

// A connection that took the request and says no more, until the app itself gives it up.
const silence = (init: RequestInit) =>
  new Promise<never>((_, reject) => init.signal?.addEventListener("abort", () => reject(new DOMException("Aborted", "AbortError"))));

function server(answer: (init: RequestInit) => Promise<Response>) {
  vi.stubGlobal("fetch", (_url: string, init: RequestInit) => answer(init));
}

// How it ended, once this long has passed; or that it has not.
async function after(ms: number, asked: Promise<unknown>) {
  const ended = asked.then((answer) => ({ answer }), (failure: unknown) => ({ failure }));
  await vi.advanceTimersByTimeAsync(ms);
  return Promise.race([ended, Promise.resolve("still waiting" as const).then((waiting) => waiting)]);
}

beforeEach(() => vi.useFakeTimers());

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe("a server that never answers", () => {
  it.each([
    ["a record read", () => api.pens()],
    ["a record saved", () => api.createDose(dose)],
    ["a record deleted", () => api.deleteDose("d1")],
  ])("is as good as no connection for %s", async (_, ask) => {
    server(silence);
    const ended = await after(MINUTES, ask());
    expect(ended).toEqual({ failure: expect.any(ApiError) });
    expect((ended as { failure: ApiError }).failure.status).toBe(0);
  });

  it("is so too when it stops halfway through its answer", async () => {
    server(async (init) => ({ ok: true, status: 200, headers: new Headers(), json: () => silence(init) }) as unknown as Response);
    expect(await after(MINUTES, api.pens())).toMatchObject({ failure: { status: 0 } });
  });

  // They wait on a model, on the product database or on LibreLinkUp, whose own limits the server keeps.
  it.each([
    ["a meal estimated", () => api.estimate({ photos: [], description: "soup" } as unknown as EstimateInput)],
    ["a food estimated", () => api.estimateFood({ photos: [], clip: null, description: "soup", language: "en" })],
    ["a label read", () => api.readLabel(new Blob(), "en")],
    ["a product looked up", () => api.product("12345678")],
    ["an account linked", () => api.linkGlucose({} as Parameters<typeof api.linkGlucose>[0])],
  ])("is waited for by %s", async (_, ask) => {
    server(silence);
    expect(await after(MINUTES, ask())).toBe("still waiting");
  });
});

it("gives up nothing that was answered", async () => {
  const given: AbortSignal[] = [];
  server(async (init) => {
    given.push(init.signal!);
    return new Response("[]");
  });
  expect(await api.pens()).toEqual([]);
  await vi.advanceTimersByTimeAsync(MINUTES);
  expect(given[0]?.aborted ?? false).toBe(false);
  expect(vi.getTimerCount()).toBe(0);
});
