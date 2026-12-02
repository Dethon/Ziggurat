import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "./api";
import { timeline } from "./log";
import { markAmount } from "./components/LoggedMarks";
import { translator } from "./i18n";
import { barWidth, entriesIn, marksOf, pearlsOf, placeLabels, pointed, reaches, runBoxes, scaleWords, sessionSpan, tagBox, timeTicks, type Box } from "./overlay";
import type { BloodReading, Dose, Exercise, Meal } from "./types";

const HOUR = 3_600_000;
const from = Date.parse("2026-10-14T12:00:00Z");
const to = from + 24 * HOUR;
const at = (hours: number) => new Date(from + hours * HOUR).toISOString();

const meal = (id: string, hours: number, carbs: number[] = [40]): Meal => ({
  id,
  eatenAt: at(hours),
  notes: null,
  outcome: "unknown",
  hasPhoto: false,
  firstEstimate: null,
  doses: [],
  items: carbs.map((grams) => ({
    name: "toast",
    portion: null,
    grams: null,
    carbsPer100g: null,
    carbsLow: grams,
    carbs: grams,
    carbsHigh: grams,
    source: "manual",
    confidence: null,
    edited: false,
  })),
});

const dose = (id: string, hours: number, units: number, kind: Dose["kind"] = "rapid"): Dose => ({
  id,
  takenAt: at(hours),
  units,
  kind,
  note: null,
  mealIds: [],
});

const walk = (id: string, start: number, end: number | null): Exercise => ({
  id,
  kind: "walk",
  name: null,
  startedAt: at(start),
  endedAt: end === null ? null : at(end),
  note: null,
});

const ids = (entries: readonly { id: string }[]) => entries.map((entry) => entry.id);
const frame = { from, to, width: 240 };

describe("a session's span", () => {
  it("is from its start to its end", () => {
    expect(sessionSpan(walk("w", 1, 2), to)).toEqual({ from: from + HOUR, to: from + 2 * HOUR });
  });

  it("reaches now while it runs, and never past the longest a session can be", () => {
    expect(sessionSpan(walk("w", 20, null), to)).toEqual({ from: from + 20 * HOUR, to });
    expect(sessionSpan(walk("forgotten", 2, null), to)).toEqual({ from: from + 2 * HOUR, to: from + 14 * HOUR });
  });
});

describe("what the curve's period holds", () => {
  it("leaves out what was eaten or taken before it or after it", () => {
    const entries = timeline(
      [meal("early", -1), meal("in", 3), meal("later", 25)],
      [dose("early dose", -0.1, 2), dose("in dose", 4, 2)],
    );
    expect(ids(entriesIn(entries, from, to))).toEqual(["in dose", "in"]);
  });

  it("keeps a session that was going as it began, and leaves out one over by then", () => {
    const entries = timeline([], [], [walk("across", -1, 1), walk("over", -3, -2), walk("later", 25, null)]);
    expect(ids(entriesIn(entries, from, to))).toEqual(["across"]);
  });
});

// A log read for a shorter period would show the days before it with nothing logged in them.
describe("whether a log is enough for a curve", () => {
  it("is so when it begins with the curve, asked a moment apart, or before it", () => {
    expect(reaches(at(0), at(0))).toBe(true);
    expect(reaches(new Date(from + 500).toISOString(), at(0))).toBe(true);
    expect(reaches(at(-72), at(0))).toBe(true);
  });

  it("is not when it begins after the curve does", () => {
    expect(reaches(at(0), at(-12))).toBe(false);
    expect(reaches(at(0), at(-6 * 24))).toBe(false);
  });
});

describe("how much of it there was", () => {
  const amount = (entry: ReturnType<typeof timeline>[number]) => markAmount(entry, to, translator("en"), "en", "mgdl");
  const of = (session: Exercise) => amount(timeline([], [], [session])[0]);

  it("is how long a session took, or has taken so far", () => {
    expect(of(walk("done", 1, 2))).toBe("1\u00a0h");
    expect(of(walk("running", 23, null))).toBe("1\u00a0h");
  });

  it("is no made-up length for one she forgot to stop", () => {
    expect(of(walk("forgotten", 2, null))).toBe("Over 12 hours");
  });
});

describe("the marks over the curve", () => {
  it("stand where they happened, each kind apart", () => {
    const entries = timeline([meal("m", 6)], [dose("r", 12, 4), dose("b", 18, 10, "basal")], [walk("w", 2, 3)]);
    const marks = marksOf(entries, frame);
    expect(marks.carbs.map(({ id, x }) => [id, x])).toEqual([["m", 60]]);
    expect(marks.rapid.map(({ id, x }) => [id, x])).toEqual([["r", 120]]);
    expect(marks.basal.map(({ id, x }) => [id, x])).toEqual([["b", 180]]);
    expect(marks.exercise).toEqual([{ id: "w", x: 20, width: 10 }]);
  });

  it("count a meal's carbs as the Log shows them, each food in whole grams", () => {
    expect(marksOf(timeline([meal("m", 6, [10.4, 10.4])], []), frame).carbs[0].value).toBe(20);
  });

  it("are as tall as they are large, the largest of a kind at full height", () => {
    const { carbs, rapid } = marksOf(
      timeline([meal("small", 6, [50]), meal("large", 8, [200])], [dose("half", 6, 10), dose("whole", 8, 20)]),
      frame,
    );
    expect(Object.fromEntries(carbs.map(({ id, size }) => [id, size]))).toEqual({ small: 0.25, large: 1 });
    expect(Object.fromEntries(rapid.map(({ id, size }) => [id, size]))).toEqual({ half: 0.5, whole: 1 });
  });

  it("do not make a lone snack or a lone small dose look like a large one", () => {
    const { carbs, rapid } = marksOf(timeline([meal("snack", 6, [10])], [dose("small", 6, 1)]), frame);
    expect(carbs[0].size).toBeLessThanOrEqual(0.1);
    expect(rapid[0].size).toBeLessThanOrEqual(0.2);
  });

  it("cut a session at the edges of the period", () => {
    const { exercise } = marksOf(timeline([], [], [walk("across", -1, 1), walk("running", 23, null)]), frame);
    expect(exercise).toEqual([
      { id: "running", x: 230, width: 10 },
      { id: "across", x: 0, width: 10 },
    ]);
  });
});

describe("a bar's width", () => {
  it("is a readable one over a day and thins as the period grows, never to nothing", () => {
    expect(barWidth(278, 1)).toBe(8);
    expect(barWidth(278, 14)).toBeLessThan(barWidth(278, 7));
    expect(barWidth(278, 90)).toBeGreaterThanOrEqual(1);
  });
});

describe("what she points at", () => {
  const entries = timeline([meal("lunch", 6), meal("snack", 9)], [dose("for lunch", 6, 4)], [walk("walk", 11, 13)]);

  it("is what was logged within reach, the closest first", () => {
    expect(ids(pointed(entries, from + 5.8 * HOUR, HOUR, to))).toEqual(["lunch", "for lunch"]);
    expect(ids(pointed(entries, from + 8 * HOUR, 2.5 * HOUR, to))).toEqual(["snack", "lunch", "for lunch"]);
  });

  it("is a session anywhere along it", () => {
    expect(ids(pointed(entries, from + 12 * HOUR, 60_000, to))).toEqual(["walk"]);
  });

  it("is nothing away from everything, and never more than fits the line", () => {
    expect(pointed(entries, from + 20 * HOUR, HOUR, to)).toEqual([]);
    expect(pointed(entries, from + 8 * HOUR, 24 * HOUR, to)).toHaveLength(3);
  });
});

describe("the labels", () => {
  const label = (x: number, value: number, spots = [{ x, y: 20 }], kind = "rapid") => ({ id: `${x}`, kind, width: 20, value, spots });
  const placed = (labels: ReturnType<typeof label>[], taken: Box[] = []) => placeLabels(labels, taken, 200);

  it("give way to the larger value where two would overlap", () => {
    expect(ids(placed([label(50, 1), label(60, 4), label(100, 2)]))).toEqual(["60", "100"]);
  });

  it("take their next place when the first is taken", () => {
    expect(placed([label(50, 4), label(52, 1, [{ x: 52, y: 20 }, { x: 80, y: 20 }])])).toEqual([
      { id: "50", x: 50, y: 20 },
      { id: "52", x: 80, y: 20 },
    ]);
  });

  it("never cover the curve or a bar", () => {
    const curve = { left: 55, right: 56, top: 0, bottom: 100 };
    expect(placed([label(50, 4, [{ x: 50, y: 20 }, { x: 80, y: 20 }])], [curve])).toEqual([{ id: "50", x: 80, y: 20 }]);
    expect(placed([label(50, 4)], [curve])).toEqual([]);
  });

  it("stay inside the chart", () => {
    expect(placed([label(2, 1), label(199, 1)]).map(({ x }) => x)).toEqual([10, 190]);
  });

  it("are left off a kind most of whose bars would have none, and kept on the other", () => {
    const crowded = [50, 52, 54, 56, 58].map((x) => label(x, x));
    expect(ids(placed([...crowded, label(120, 30, [{ x: 120, y: 60 }], "carbs")]))).toEqual(["120"]);
  });
});

describe("where the curve runs", () => {
  it("is boxed a step at a time, so nothing fits through a steep one, and is open where the sensor was silent", () => {
    const boxes = runBoxes([
      [
        { x: 0, y: 10 },
        { x: 5, y: 90 },
        { x: 10, y: 40 },
      ],
      [{ x: 50, y: 20 }],
    ]);
    expect(boxes).toEqual([
      { left: 0, right: 5, top: 10, bottom: 90 },
      { left: 5, right: 10, top: 40, bottom: 90 },
      { left: 50, right: 50, top: 20, bottom: 20 },
    ]);
  });
});

describe("the times named", () => {
  const local = (ticks: readonly number[]) => ticks.map((tick) => new Date(tick));

  it("are whole hours within a day, evenly apart", () => {
    const ticks = timeTicks(from + 17 * 60_000, to + 17 * 60_000, 6);
    expect(ticks.length).toBeGreaterThan(2);
    expect(ticks.length).toBeLessThanOrEqual(6);
    expect(local(ticks).every((tick) => tick.getMinutes() === 0 && tick.getHours() % 4 === 0)).toBe(true);
  });

  it("are midnights over days, on her phone's clock", () => {
    for (const days of [7, 14, 90]) {
      const ticks = timeTicks(to - days * 24 * HOUR, to, 4);
      expect(ticks.length).toBeGreaterThan(1);
      expect(ticks.length).toBeLessThanOrEqual(4);
      expect(local(ticks).every((tick) => tick.getHours() === 0 && tick.getMinutes() === 0)).toBe(true);
    }
  });
});

describe("the log a period asks for", () => {
  afterEach(() => vi.unstubAllGlobals());

  it("is every meal since it began, a page at a time", async () => {
    const asked: URL[] = [];
    vi.stubGlobal("fetch", async (address: string) => {
      const url = new URL(address, "https://sugary.test");
      asked.push(url);
      const page = Array.from({ length: url.searchParams.get("skip") === "0" ? 200 : 3 }, () => meal("m", 1));
      return new Response(JSON.stringify(page), { headers: { "Content-Type": "application/json" } });
    });

    expect(await api.allMeals("2026-10-01T00:00:00Z")).toHaveLength(203);
    expect(asked.map((url) => url.pathname)).toEqual(["/api/meals", "/api/meals"]);
    expect(asked.map((url) => url.searchParams.get("from"))).toEqual(["2026-10-01T00:00:00Z", "2026-10-01T00:00:00Z"]);
    expect(asked.map((url) => url.searchParams.get("skip"))).toEqual(["0", "200"]);
  });
});

const prick = (id: string, hours: number, mgPerDl: number): BloodReading => ({ id, mgPerDl, measuredAt: at(hours), note: null });

describe("a blood reading's amount", () => {
  const entry = timeline([], [], [], [prick("p", 2, 52)])[0];

  it("is the glucose in her blood, in her unit", () => {
    expect(markAmount(entry, to, translator("en"), "en", "mgdl")).toBe("52 mg/dL");
    expect(markAmount(entry, to, translator("es"), "es", "mmol")).toBe("2,9 mmol/L");
  });
});

describe("the pearls", () => {
  const frame = { from, to, width: 240, height: 100, low: 40, high: 250 };

  it("stand where her blood was, on the curve's own scale", () => {
    const entries = timeline([meal("lunch", 1)], [], [], [prick("low", 6, 54), prick("high", 18, 250)]);
    expect(pearlsOf(entries, frame)).toEqual([
      { id: "high", x: 180, y: 0 },
      { id: "low", x: 60, y: (196 / 210) * 100 },
    ]);
  });

  it("hold a reading beyond the chart at its edge, and leave out one outside the period", () => {
    const entries = timeline([], [], [], [prick("lo", 1, 25), prick("before", -1, 60), prick("after", 25, 60)]);
    expect(pearlsOf(entries, frame)).toEqual([{ id: "lo", x: 10, y: 100 }]);
  });
});

describe("a phone's words for the curve's scale, inside its plot", () => {
  const floor = 150;
  const width = 300;
  const top = "13.9";
  const high = { text: "10.0", y: 40 };
  const low = { text: "3.9", y: 100 };
  const set = (curve: readonly Box[] = [], edges = { high, low }) =>
    scaleWords(top, edges.high, edges.low, { width, floor }, curve).map(({ text, y, end }) => ({ text, y, end }));
  // The curve, a box a step, where it crosses the chart's left end, or the whole of it.
  const curveAt = (top: number, bottom: number, right = 40): Box[] => [{ left: 0, right, top, bottom }];

  it("sets them at the left: the top's under the top, the high edge's over its line, the low edge's under its", () => {
    expect(set()).toEqual([
      { text: "13.9", y: 11, end: false },
      { text: "10.0", y: 35, end: false },
      { text: "3.9", y: 112, end: false },
    ]);
  });

  it("sets an edge's on the other side of its line where the curve runs through the first", () => {
    expect(set(curveAt(28, 36))).toContainEqual({ text: "10.0", y: 52, end: false });
    expect(set(curveAt(104, 110))).toContainEqual({ text: "3.9", y: 95, end: false });
  });

  it("sets an edge's at the right end, outside her band, where the curve runs through both sides at the left", () => {
    expect(set(curveAt(20, 60))).toContainEqual({ text: "10.0", y: 35, end: true });
  });

  it("sets an edge's at the left inside her band, over the curve, where the curve runs through every place for it", () => {
    const words = scaleWords(top, high, low, { width, floor }, curveAt(20, 120, width));
    expect(words.find(({ text }) => text === "10.0")).toMatchObject({ y: 52, end: false, overCurve: true });
    expect(words.find(({ text }) => text === "3.9")).toMatchObject({ y: 95, end: false, overCurve: true });
  });

  it("draws only a word with no place clear of the curve over it", () => {
    const words = scaleWords(top, high, low, { width, floor }, curveAt(20, 60, width));
    expect(words.find(({ text }) => text === "3.9")).toMatchObject({ overCurve: false });
  });

  it("sets the high edge's under its line when the top leaves no room over it", () => {
    expect(set([], { high: { text: "10.0", y: 8 }, low })).toContainEqual({ text: "10.0", y: 20, end: false });
  });

  it("sets the low edge's over its line when the floor leaves no room under it", () => {
    expect(set([], { high, low: { text: "3.0", y: 140 } })).toContainEqual({ text: "3.0", y: 135, end: false });
  });

  it("sets the top's at the right end when it would touch the high edge's at the left", () => {
    expect(set([], { high: { text: "13.0", y: 20 }, low })).toEqual([
      { text: "13.9", y: 11, end: true },
      { text: "13.0", y: 15, end: false },
      { text: "3.9", y: 112, end: false },
    ]);
  });

  it("boxes each word's tag where it is set, for the curve and the amounts to keep clear of", () => {
    const [, left] = scaleWords(top, high, low, { width, floor }, []);
    expect(left).toMatchObject({ x: 4, box: { left: 1, right: 4 + 4 * 6.2 + 3, top: 25, bottom: 38 } });
    const [, right] = scaleWords(top, high, low, { width, floor }, curveAt(20, 60));
    expect(right).toMatchObject({ x: 296, box: { left: 296 - 4 * 6.2 - 3, right: 299, top: 25, bottom: 38 } });
  });

  it("is a tag a little wider than its letters, from just over their tops to just under their feet", () => {
    expect(tagBox({ x: 4, y: 35, end: false }, 20)).toEqual({ left: 1, right: 27, top: 25, bottom: 38 });
    expect(tagBox({ x: 296, y: 35, end: true }, 20)).toEqual({ left: 273, right: 299, top: 25, bottom: 38 });
  });
});
