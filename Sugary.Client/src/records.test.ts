import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { api, ApiError } from "./api";
import { scaled } from "./carbs";
import { openEdit, type Editable } from "./edit";
import { toLocalInput } from "./format";
import { retypeRange, switchRangeUnit } from "./glucose";
import { translator } from "./i18n";
import {
  bloodRecord,
  dayRecord,
  doseRecord,
  exerciseRecord,
  foodRecord,
  mealRecord,
  measurementRecord,
  penRecord,
  periodRecord,
  putDoseBack,
  rangeRecord,
  recipeRecord,
} from "./records";
import type { Dose, Exercise, Food, GlucoseLink, Meal, MealItem, Recipe, SaveDose } from "./types";

const t = translator("en");

// What the server answers a save with, and what it was asked last.
let answer: { status: number; body: unknown };
let asked: { url: string; body: Record<string, unknown> } | null;

beforeEach(() => {
  asked = null;
  vi.stubGlobal("fetch", async (url: string, init: RequestInit) => {
    asked = { url, body: JSON.parse(String(init.body)) };
    return new Response(JSON.stringify(answer.body), { status: answer.status });
  });
});

afterEach(() => {
  vi.unstubAllGlobals();
});

const item = (name: string): MealItem => ({
  name,
  portion: null,
  grams: null,
  carbsPer100g: null,
  carbsLow: 10,
  carbs: 10,
  carbsHigh: 10,
  source: "manual",
  confidence: null,
  edited: false,
});
const meal: Meal = {
  id: "m1",
  eatenAt: "2026-11-05T14:05:32+00:00",
  notes: "one bowl",
  outcome: "unknown",
  hasPhoto: true,
  firstEstimate: { low: 10, best: 20, high: 30 },
  items: [item("toast"), item("jam")],
  doses: [],
};
const session: Exercise = {
  id: "e1",
  kind: "walk",
  name: null,
  startedAt: "2026-11-05T09:00:37+00:00",
  endedAt: "2026-11-05T09:30:50+00:00",
  note: null,
};
const food: Food = {
  id: "f1",
  name: "Harina",
  carbsPer100g: 72,
  unit: "g",
  portionGrams: 30,
  portionCarbs: null,
  barcode: "100",
  source: "label",
  uses: 0,
  lastUsedAt: null,
};
const recipe: Recipe = {
  id: "r1",
  name: "Bizcocho",
  cookedGrams: null,
  servings: 8,
  ingredients: [{ foodId: "f1", amount: 250 }],
  uses: 3,
  lastUsedAt: null,
};
const link = { unit: "mmol", targetLow: 80, targetHigh: 140 } as GlucoseLink;

// Each record as it is kept, one field changed on its sheet, and what goes out for it: the record's own
// seconds, tenths and all, that field changed, and beside it what the sheet opened with. `now` is the
// record as another phone left it, for the refusal.
interface Case<R, F extends object, B extends object> {
  record: Editable<R, F, B>;
  opened: R;
  change: Partial<F>;
  url: string;
  sends: Partial<B>;
  now: R;
}
const of = <R, F extends object, B extends object>(name: string, one: Case<R, F, B>) =>
  [name, one as unknown as Case<object, object, object>] as const;

const cases = [
  of("a meal", {
    record: mealRecord,
    opened: meal,
    change: { notes: "two bowls" },
    url: "/api/meals/m1",
    sends: { notes: "two bowls" },
    now: { ...meal, notes: "half a bowl", outcome: "high", items: [item("toast")] },
  }),
  of("a dose", {
    record: doseRecord("es"),
    opened: { id: "d1", takenAt: "2026-11-05T09:00:37+00:00", units: 4.5, kind: "rapid", note: null, mealIds: ["m1"] },
    change: { note: "late" },
    url: "/api/doses/d1",
    sends: { note: "late" },
    now: { id: "d1", takenAt: "2026-11-05T09:10:00+00:00", units: 5, kind: "basal", note: "early", mealIds: [] },
  }),
  of("a session", {
    record: exerciseRecord,
    opened: session,
    change: { note: "hills" },
    url: "/api/exercise/e1",
    sends: { note: "hills" },
    now: { ...session, kind: "other", name: "climbing", endedAt: null, note: "flat" },
  }),
  of("a blood reading", {
    record: bloodRecord("mmol"),
    opened: { id: "b1", mgPerDl: 100.4, measuredAt: "2026-11-05T09:00:37+00:00", note: null },
    change: { note: "again" },
    url: "/api/blood-readings/b1",
    sends: { note: "again" },
    now: { id: "b1", mgPerDl: 110, measuredAt: "2026-11-05T09:02:00+00:00", note: "first" },
  }),
  of("a pen", {
    record: penRecord,
    opened: { id: "p1", kind: "basal", insulin: "Basal pen", openedOn: "2026-10-20", days: 56, replaceOn: "2026-12-15", replacedOn: null },
    change: { days: "60" },
    url: "/api/pens/p1",
    sends: { days: 60 },
    now: { id: "p1", kind: "basal", insulin: "Other pen", openedOn: "2026-10-21", days: 40, replaceOn: "2026-11-30", replacedOn: null },
  }),
  of("a period", {
    record: periodRecord("2026-11-07"),
    opened: { id: "q1", start: "2026-11-01", end: null },
    change: { start: "2026-11-02" },
    url: "/api/periods/q1",
    sends: { start: "2026-11-02" },
    now: { id: "q1", start: "2026-11-03", end: "2026-11-06" },
  }),
  of("a day", {
    record: dayRecord,
    opened: { day: "2026-11-05", text: "tired", flow: "light", symptoms: ["cramps"] },
    change: { flow: "medium" },
    url: "/api/day-notes/2026-11-05",
    sends: { flow: "medium" },
    now: { day: "2026-11-05", text: "", flow: "heavy", symptoms: ["acne"] },
  }),
  of("a measurement", {
    record: measurementRecord("es"),
    opened: { id: "w1", kind: "weight" as const, on: "2026-11-05", value: 60.123 },
    change: { on: "2026-11-04" },
    url: "/api/measurements/w1",
    sends: { on: "2026-11-04" },
    now: { id: "w1", kind: "weight" as const, on: "2026-11-03", value: 61 },
  }),
  of("her range", {
    record: rangeRecord,
    opened: link,
    change: { ...switchRangeUnit({ unit: "mmol", low: 80, high: 140, lowText: "4.4", highText: "7.8" }, "mgdl") },
    url: "/api/glucose/settings",
    sends: { unit: "mgdl" },
    now: { ...link, unit: "mgdl", targetLow: 70, targetHigh: 180 } as GlucoseLink,
  }),
  of("a food", {
    record: foodRecord,
    opened: food,
    change: { name: "Harina integral" },
    url: "/api/foods/f1",
    sends: { name: "Harina integral" },
    now: { ...food, name: "Harina de trigo", carbsPer100g: null, portionGrams: null, portionCarbs: 20, source: "manual" },
  }),
  of("a recipe", {
    record: recipeRecord,
    opened: recipe,
    change: { servings: "10" },
    url: "/api/recipes/r1",
    sends: { servings: 10 },
    now: { ...recipe, cookedGrams: 900, servings: null, ingredients: [{ foodId: "f2", amount: 100 }] },
  }),
];

describe.each(cases)("%s on its sheet", (_, { record, opened, change, url, sends, now }) => {
  const nothing = { saved: () => {}, elsewhere: () => {}, reread: () => {} };

  it("sends the field she changed and the rest exactly as recorded, beside what it opened with", async () => {
    const edit = openEdit(record, { record: opened }, t);
    expect(edit.state().canSave).toBe(false);
    edit.set(change);
    answer = { status: 200, body: opened };
    await edit.save(nothing);

    const recorded = record.recorded(opened);
    expect(asked?.url).toBe(url);
    expect(asked?.body).toEqual({ ...recorded, ...sends, loaded: recorded });
  });

  it("shows it as it is now once it changed elsewhere, with nothing of its own to save", async () => {
    const edit = openEdit(record, { record: opened }, t);
    edit.set(change);
    answer = { status: 409, body: { current: now } };
    await edit.save(nothing);

    expect(edit.state()).toMatchObject({ record: now, canSave: false, error: t("errorChangedElsewhere") });
    expect(record.read(edit.state().fields, now)).toEqual(record.read(record.shown(now), now));
  });
});

describe("a meal's sheet", () => {
  const opened = () => openEdit(mealRecord, { record: meal }, t);

  it("has a change to save once a food changes, goes or comes", () => {
    const foods = opened().state().fields.items;
    for (const items of [[scaled(foods[0], 0.5), foods[1]], foods.slice(1), [...foods, foods[0]]]) {
      const edit = opened();
      edit.set({ items });
      expect(edit.state().canSave).toBe(true);
    }
  });

  it("has one by its notes, time or outcome, but not by spaces around the notes or a time emptied", () => {
    for (const [change, canSave] of [
      [{ notes: " one bowl " }, false],
      [{ when: "" }, false],
      [{ notes: "" }, true],
      [{ when: "2026-01-01T10:00" }, true],
      [{ outcome: "high" as const }, true],
    ] as const) {
      const edit = opened();
      edit.set(change);
      expect(edit.state().canSave).toBe(canSave);
    }
  });
});

describe("a day's sheet", () => {
  it("has a change to save as the day is kept: not for spaces around the words, nor the order she taps symptoms in", () => {
    const edit = openEdit(dayRecord, { record: { day: "2026-11-05", text: "tired", flow: null, symptoms: ["cramps", "nausea"] } }, t);
    edit.set({ text: " tired ", symptoms: ["nausea", "cramps"] });
    expect(edit.state().canSave).toBe(false);
    edit.set({ flow: "light" });
    expect(edit.state().canSave).toBe(true);
  });
});

describe("a session's sheet", () => {
  const saving = async (change: Partial<{ when: string; minutes: string }>, record = session) => {
    const edit = openEdit(exerciseRecord, { record }, t);
    edit.set(change);
    answer = { status: 200, body: record };
    await edit.save({ saved: () => {}, elsewhere: () => {}, reread: () => {} });
    return asked!.body;
  };

  // Counted from the start as the sheet shows it, to the minute, 45 minutes were kept as 44 and some.
  it("ends it the minutes she gives after the start it has, seconds and all", async () => {
    expect(await saving({ minutes: "45" })).toMatchObject({
      startedAt: "2026-11-05T09:00:37+00:00",
      endedAt: "2026-11-05T09:45:37.000Z",
    });
    expect(await saving({ minutes: "20" }, { ...session, endedAt: null })).toMatchObject({ endedAt: "2026-11-05T09:20:37.000Z" });
  });

  it("moves its end with its start", async () => {
    expect(await saving({ when: toLocalInput("2026-11-05T09:10:00Z") })).toMatchObject({
      startedAt: "2026-11-05T09:10:00.000Z",
      endedAt: "2026-11-05T09:40:00.000Z",
    });
  });
});

describe("her range's form", () => {
  // Read back from what mmol/L shows, 140 would be 141, and go out as her change.
  it("sends the end she typed and the other as recorded", async () => {
    const edit = openEdit(rangeRecord, { record: link }, t);
    edit.set((draft) => retypeRange(draft, "low", "4.0"));
    answer = { status: 200, body: link };
    await edit.save({ saved: () => {}, elsewhere: () => {}, reread: () => {} });
    expect(asked!.body).toMatchObject({ unit: "mmol", targetLow: 72, targetHigh: 140 });
  });
});

describe("a food's sheet", () => {
  it("calls numbers she typed hers, no longer the label's", async () => {
    const edit = openEdit(foodRecord, { record: food }, t);
    edit.set({ density: "70,5" });
    answer = { status: 200, body: food };
    await edit.save({ saved: () => {}, elsewhere: () => {}, reread: () => {} });
    expect(asked!.body).toMatchObject({ carbsPer100g: 70.5, source: "manual", portionGrams: 30 });
  });
});

describe("a record deleted", () => {
  const deletes = [
    api.deleteMeal,
    api.deleteDose,
    api.deleteExercise,
    api.deleteBloodReading,
    api.deletePen,
    api.deletePeriod,
    api.deleteMeasurement,
    api.deleteFood,
    api.deleteRecipe,
  ];

  // Deleted already from another phone: what she asked for is so, and was said to have failed.
  it("is deleted when it was gone already", async () => {
    vi.stubGlobal("fetch", async () => new Response(null, { status: 404 }));
    for (const remove of deletes) {
      await expect(remove("x1")).resolves.toBeUndefined();
    }
  });

  it("is not when the server refuses", async () => {
    vi.stubGlobal("fetch", async () => new Response(null, { status: 409 }));
    for (const remove of deletes) {
      await expect(remove("x1")).rejects.toBeInstanceOf(ApiError);
    }
  });
});

// A dose she deleted and takes back. The meal it was for may have been deleted from her other phone since, and no
// sheet is open to take it off: refused over that, the dose was gone from her log.
describe("a dose put back", () => {
  const dose: Dose = { id: "d1", takenAt: "2026-11-05T09:00:37+00:00", units: 6, kind: "rapid", note: "lunch", mealIds: ["m1", "m2", "m3"] };
  // The server with these meals: it refuses a dose for any other, and keeps the rest.
  function serverWith(...meals: string[]) {
    const sent: { id: string | null; body: SaveDose }[] = [];
    vi.stubGlobal("fetch", async (url: string, init: RequestInit) => {
      const body = JSON.parse(String(init.body)) as SaveDose;
      sent.push({ id: new URL(url, "https://sugary").searchParams.get("id"), body });
      const gone = body.mealIds.filter((id) => !meals.includes(id));
      return gone.length > 0
        ? Response.json({ detail: "Said in English", code: "meal-gone", mealIds: gone }, { status: 400 })
        : Response.json({ id: "d2", ...body }, { status: 201 });
    });
    return sent;
  }

  it("has every value she recorded", async () => {
    const sent = serverWith("m1", "m2", "m3");
    expect(await putDoseBack(dose, "again")).toEqual({ ...dose, id: "d2" });
    expect(sent.map((one) => one.id)).toEqual(["again"]);
  });

  it("goes back for the meals there still are", async () => {
    serverWith("m2");
    expect(await putDoseBack(dose, "again")).toEqual({ ...dose, id: "d2", mealIds: ["m2"] });
    serverWith();
    expect(await putDoseBack(dose, "again")).toEqual({ ...dose, id: "d2", mealIds: [] });
  });

  it("is refused for anything else as any dose is, asked once", async () => {
    answer = { status: 400, body: { code: "in-future" } };
    await expect(putDoseBack(dose, "again")).rejects.toMatchObject({ code: "in-future" });
    answer = { status: 400, body: { code: "meal-gone", mealIds: [] } };
    await expect(putDoseBack(dose, "again")).rejects.toMatchObject({ code: "meal-gone" });
  });
});
