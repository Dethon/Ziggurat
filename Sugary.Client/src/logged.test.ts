import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { readAgain, readOlder, type Logged } from "./logged";
import type { Dose, Meal } from "./types";

const HOUR = 3_600_000;
const NEWEST = Date.parse("2026-11-19T12:00:00Z");
const at = (hoursAgo: number) => new Date(NEWEST - hoursAgo * HOUR).toISOString();
const meal = (id: string, hoursAgo: number): Meal => ({
  id, eatenAt: at(hoursAgo), notes: null, outcome: "unknown", hasPhoto: false, firstEstimate: null, items: [], doses: [],
});
const dose = (id: string, hoursAgo: number): Dose => ({ id, takenAt: at(hoursAgo), units: 4, kind: "rapid", note: null, mealIds: [] });

// Her log on the server: 260 meals eight hours apart, m0 the newest, and a dose with each.
let meals: Meal[];
let doses: Dose[];

beforeEach(() => {
  meals = Array.from({ length: 260 }, (_, i) => meal(`m${i}`, i * 8));
  doses = meals.map((_, i) => dose(`d${i}`, i * 8));
  vi.stubGlobal("fetch", async (url: string) => {
    const { pathname, searchParams } = new URL(url, "https://sugary");
    const [skip, take] = [Number(searchParams.get("skip")), Number(searchParams.get("take"))];
    const [from, to] = [searchParams.get("from"), searchParams.get("to")];
    const asked = (at: string) => (!from || Date.parse(at) >= Date.parse(from)) && (!to || Date.parse(at) < Date.parse(to));
    const all: Record<string, { id: string }[]> = {
      "/api/meals": meals.filter((m) => asked(m.eatenAt)),
      "/api/doses": doses.filter((d) => asked(d.takenAt)),
      "/api/exercise": [],
      "/api/blood-readings": [],
    };
    return Response.json(all[pathname].slice(skip, skip + Math.min(take, 200)));
  });
});

afterEach(() => {
  vi.unstubAllGlobals();
});

const nothing: Logged = { meals: [], doses: [], sessions: [], readings: [], more: false };
const ids = (of: readonly { id: string }[]) => of.map((one) => one.id);
const range = (letter: string, from: number, to: number) => Array.from({ length: to - from }, (_, i) => `${letter}${from + i}`);

async function pages(count: number): Promise<Logged> {
  let log = nothing;
  for (let page = 0; page < count; page++) {
    log = await readOlder({ current: log });
  }
  return log;
}

describe("her log a page at a time", () => {
  it("opens on her newest meals, with the doses of the days they span", async () => {
    const log = await readAgain({ current: nothing });
    expect(ids(log.meals)).toEqual(range("m", 0, 50));
    expect(log.more).toBe(true);
    expect(log.doses.length).toBeGreaterThanOrEqual(50);
    expect(log.doses.length).toBeLessThan(55);
  });

  it("goes on with the older ones, and every dose there is once there are no older meals", async () => {
    expect(ids((await pages(2)).meals)).toEqual(range("m", 0, 100));
    const all = await pages(6);
    expect(all.more).toBe(false);
    expect(ids(all.meals)).toEqual(range("m", 0, 260));
    expect(all.doses).toHaveLength(260);
  });

  // One noted on another phone moves every older one a place down, and one deleted there a place up: paged by how many
  // were shown, the first came twice, and the second took the next one with it, a meal nobody was then shown.
  it("shows every meal once when one was noted and others deleted elsewhere meanwhile", async () => {
    const log = await pages(1);
    meals = [meal("new", -1), ...meals.filter((m) => !["m7", "m8", "m49"].includes(m.id))];
    expect(ids((await readOlder({ current: log })).meals)).toEqual(["new", "m0", ...range("m", 1, 7), ...range("m", 9, 49), ...range("m", 50, 100)]);
  });

  it("shows two eaten at the same moment, one on each side of the page's end", async () => {
    meals.splice(50, 0, { ...meal("twin", 0), eatenAt: meals[49].eatenAt });
    expect(ids((await pages(2)).meals)).toEqual([...range("m", 0, 50), "twin", ...range("m", 50, 100)]);
  });
});

// A save refused over a meal deleted elsewhere, made far down the list: read again from its newest page alone, the
// place she was at was gone, and with it the meals of those days to choose from.
describe("the log read again", () => {
  it("goes as far back as what is shown, with what changed in it", async () => {
    const held = { current: await pages(5) };
    expect(held.current.meals).toHaveLength(250);
    meals = [meal("new", -1), ...meals.filter((m) => m.id !== "m240")];

    const log = await readAgain(held);
    expect(ids(log.meals)).toEqual(["new", ...range("m", 0, 240), ...range("m", 241, 250)]);
    expect(log.more).toBe(true);
    expect(ids(log.doses)).toEqual(ids(held.current.doses));
  });

  it("goes as far back when the last one shown is the one that is gone", async () => {
    const held = { current: await pages(2) };
    meals = meals.filter((m) => m.id !== "m99");
    const log = await readAgain(held);
    expect(ids(log.meals)).toEqual(range("m", 0, 99));
    expect(ids(log.doses)).toEqual(ids(held.current.doses));
  });

  it("is all of it where all of it is shown", async () => {
    const held = { current: await pages(6) };
    meals.push(meal("older", 5000));
    const log = await readAgain(held);
    expect(log.meals).toHaveLength(261);
    expect(log).toMatchObject({ more: false });
  });
});
