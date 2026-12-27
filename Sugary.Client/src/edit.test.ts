import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { api } from "./api";
import { askNow, changeNow, openEdit, type After } from "./edit";
import { formatDays, formatDayTime } from "./format";
import { translator } from "./i18n";
import { dayRecord, doseRecord, mealRecord, periodRecord, profileRecord } from "./records";
import type { DayNote, Dose, Exercise, Meal, Period, Profile } from "./types";

const en = translator("en");
const es = translator("es");

// The server as the app hears it: each answer in turn, and every body it was sent.
const answers: (() => Response)[] = [];
const sent: Record<string, unknown>[] = [];
const asked: string[] = [];
const answer = (status: number, body?: unknown) =>
  answers.push(() => new Response(body === undefined ? null : JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));
const refuse = (current: unknown) => answer(409, { title: "Conflict", detail: "Changed elsewhere", current });
const refuseBy = (code: string, facts: Record<string, unknown> = {}, status = 400) => answer(status, { detail: "Said in English", code, ...facts });

beforeEach(() => {
  answers.length = 0;
  sent.length = 0;
  asked.length = 0;
  vi.stubGlobal("fetch", async (url: string, init: RequestInit) => {
    asked.push(url);
    sent.push(init.body ? JSON.parse(String(init.body)) : null);
    const next = answers.shift();
    if (!next) {
      throw new TypeError("no signal");
    }
    return next();
  });
});

afterEach(() => {
  vi.unstubAllGlobals();
});

// What the screen behind the sheet was told.
function behind<R>() {
  const told: { saved: R[]; elsewhere: (R | null)[] } = { saved: [], elsewhere: [] };
  const reread = vi.fn(async (_refused: unknown) => {});
  const after: After<R> = { saved: (record) => told.saved.push(record), elsewhere: (now) => told.elsewhere.push(now), reread };
  return { told, after, reread };
}

const day: DayNote = { day: "2026-11-05", text: "tired", flow: "light", symptoms: [] };
const dose: Dose = { id: "d1", takenAt: "2026-11-05T09:00:37+00:00", units: 6, kind: "rapid", note: null, mealIds: ["m1"] };

describe("a record open in a sheet", () => {
  it("has nothing to save while its fields say what is recorded", () => {
    const edit = openEdit(dayRecord, { record: day }, en);
    expect(edit.state()).toMatchObject({ changed: false, canSave: false });

    edit.set({ text: " tired " });
    expect(edit.state().canSave).toBe(false);

    edit.set({ text: "tired, slept badly" });
    expect(edit.state()).toMatchObject({ changed: true, canSave: true });
  });

  // It shows a time to the minute: sent as shown, a time nobody touched would be taken for a change,
  // and another phone's change of it for a clash.
  it("sends a field left alone exactly as recorded, beside what it opened with", async () => {
    const { told, after } = behind<Dose>();
    const edit = openEdit(doseRecord("en"), { record: dose }, en);
    edit.set({ note: "before the walk" });
    answer(200, { ...dose, note: "before the walk" });
    await edit.save(after);

    const { id: _, ...recorded } = dose;
    expect(sent).toEqual([{ ...recorded, note: "before the walk", loaded: recorded }]);
    expect(told).toEqual({ saved: [{ ...dose, note: "before the walk" }], elsewhere: [] });
  });

  it("is busy while it is saved, and saved once however often she taps", async () => {
    const edit = openEdit(dayRecord, { record: day }, en);
    edit.set({ text: "better" });
    answer(200, { ...day, text: "better" });
    const saving = edit.save(behind<DayNote>().after);
    expect(edit.state()).toMatchObject({ busy: true, canSave: false });
    await edit.save(behind<DayNote>().after);
    await saving;

    expect(sent).toHaveLength(1);
    expect(edit.state()).toMatchObject({ busy: false, changed: false });
  });

  it("keeps what she typed when the save never reached the server, and says so in her language", async () => {
    const { told, after } = behind<DayNote>();
    const edit = openEdit(dayRecord, { record: day }, es);
    edit.set({ text: "mejor" });
    await edit.save(after);

    expect(edit.state()).toMatchObject({ fields: { text: "mejor" }, error: es("errorOffline"), busy: false, canSave: true });
    expect(told).toEqual({ saved: [], elsewhere: [] });
  });

  it("tells whoever draws it of every change, until they stop listening", () => {
    const edit = openEdit(dayRecord, { record: day }, en);
    const heard = vi.fn();
    const stop = edit.subscribe(heard);
    edit.set({ flow: "heavy" });
    const shown = edit.state();
    expect(heard).toHaveBeenCalledTimes(1);
    expect(edit.state()).toBe(shown);

    stop();
    edit.set({ flow: null });
    expect(heard).toHaveBeenCalledTimes(1);
  });

  // The day sheet read the day again after a refusal and still held what it had opened with, so the
  // next save put back the other phone's flow and symptoms, which nobody had touched on this one.
  it("is shown as it is now once it changed elsewhere, and only what she touches after that goes out", async () => {
    const { told, after } = behind<DayNote>();
    const now: DayNote = { day: day.day, text: "tired, slept badly", flow: "heavy", symptoms: ["cramps"] };
    const edit = openEdit(dayRecord, { record: day }, en);
    edit.set({ text: "better", symptoms: ["acne"] });
    refuse(now);
    await edit.save(after);

    expect(edit.state()).toMatchObject({
      record: now,
      fields: { text: "tired, slept badly", flow: "heavy", symptoms: ["cramps"] },
      error: en("errorChangedElsewhere"),
      busy: false,
      canSave: false,
    });
    expect(told).toEqual({ saved: [], elsewhere: [now] });

    edit.set({ text: "better" });
    answer(200, { ...now, text: "better" });
    await edit.save(after);
    const { day: _, ...asItWas } = now;
    expect(sent[1]).toEqual({ ...asItWas, text: "better", loaded: asItWas });
    expect(told.saved).toEqual([{ ...now, text: "better" }]);
    expect(edit.state().error).toBeNull();
  });

  it("is not saved again once it was deleted elsewhere", async () => {
    const { told, after } = behind<Dose>();
    const edit = openEdit(doseRecord("en"), { record: dose }, es);
    edit.set({ units: "7" });
    answer(404);
    await edit.save(after);

    expect(edit.state()).toMatchObject({ gone: true, canSave: false, error: es("errorDeletedElsewhere") });
    expect(told).toEqual({ saved: [], elsewhere: [null] });
    edit.set({ units: "8" });
    await edit.save(after);
    expect(sent).toHaveLength(1);
  });

  // The Glucose tab reads her range again every minute, under a form that is always open.
  it("follows its record read again elsewhere, and keeps what she is typing while that says the same", () => {
    const edit = openEdit(dayRecord, { record: day }, en);
    edit.set({ text: "better" });
    edit.follow({ ...day });
    expect(edit.state().fields.text).toBe("better");

    edit.follow({ ...day, flow: "medium" });
    expect(edit.state()).toMatchObject({ fields: { text: "tired", flow: "medium" }, changed: false, error: null });
  });

  // "Another day" opens a period still going with today filled in as its end: that is a change to save.
  it("can open with a change already in it", async () => {
    const period = { id: "q1", start: "2026-11-01", end: null };
    const edit = openEdit(periodRecord("2026-11-05"), { record: period, over: { ongoing: false } }, en);
    expect(edit.state().canSave).toBe(true);

    edit.set({ start: "2026-11-02" });
    answer(200, { ...period, start: "2026-11-02", end: "2026-11-05" });
    await edit.save(behind<Period>().after as never);
    expect(sent[0]).toEqual({ start: "2026-11-02", end: "2026-11-05", loaded: { start: "2026-11-01", end: null } });
  });

  // She had a period open in the sheet while her other phone noted one over the same days.
  it("says why when her log changed meanwhile, without waiting for the list behind to be read again, and keeps what she typed", async () => {
    const period: Period = { id: "p1", start: "2026-11-01", end: "2026-11-04" };
    const { told, after } = behind<Period>();
    const edit = openEdit(periodRecord("2026-11-09"), { record: period }, en);
    edit.set({ end: "2026-11-08" });
    const reread = vi.fn(() => new Promise<void>(() => {}));
    refuseBy("period-overlaps", { start: "2026-11-07" });
    await edit.save({ ...after, reread });

    expect(reread).toHaveBeenCalledTimes(1);
    expect(edit.state()).toMatchObject({ fields: { start: "2026-11-01", end: "2026-11-08" }, busy: false, canSave: true });
    expect(edit.state().error).toBe(en("periodOverlaps", { start: formatDays("2026-11-07", "2026-11-07", "en", String(new Date().getFullYear())) }));
    expect(told).toEqual({ saved: [], elsewhere: [] });
  });

  // The dose sheet takes a meal that is gone out of the dose, which no list has left to be unticked on.
  it("may take out of the fields what is gone, and still says why", async () => {
    const edit = openEdit(doseRecord("en"), { record: dose }, en);
    edit.set({ mealIds: ["m1", "m2"] });
    refuseBy("meal-gone", { mealIds: ["m2"] });
    await edit.save({ ...behind<Dose>().after, reread: () => edit.set({ mealIds: ["m1"] }) });

    expect(edit.state()).toMatchObject({ fields: { mealIds: ["m1"] }, error: en("doseMealGone") });
  });

  it("reads nothing again for a value of its own the server refused, nor without an answer", async () => {
    const { after, reread } = behind<DayNote>();
    const edit = openEdit(dayRecord, { record: day }, en);
    edit.set({ text: "better" });
    refuseBy("note-too-long", { max: 500 });
    await edit.save(after);
    expect(edit.state().error).toBe(en("errorNoteTooLong", { max: 500 }));
    await edit.save(after);
    expect(edit.state().error).toBe(en("errorOffline"));
    expect(reread).not.toHaveBeenCalled();
  });

  // It was about the days as they were sent: over other days it would name a clash there no longer is.
  it("takes back what it said of her changed log once a field is changed", async () => {
    const period: Period = { id: "p1", start: "2026-11-01", end: "2026-11-04" };
    const edit = openEdit(periodRecord("2026-11-09"), { record: period }, en);
    edit.set({ end: "2026-11-08" });
    await edit.save(behind<Period>().after);
    edit.set({ end: "2026-11-07" });
    expect(edit.state().error).toBe(en("errorOffline"));

    refuseBy("period-overlaps", { start: "2026-11-07" });
    await edit.save(behind<Period>().after);
    expect(edit.state().error).not.toBeNull();
    edit.set({ end: "2026-11-05" });
    expect(edit.state().error).toBeNull();
  });
});

describe("a record not saved yet", () => {
  const blank = { kind: "rapid" as const, units: "", when: "2026-11-05T09:00", note: "", mealIds: [] };

  // The answer to the first may have been lost after the server kept it: it is told that this is the same dose.
  it("goes by one name however often it is sent, and another sheet's by another", async () => {
    const edit = openEdit(doseRecord("en"), { blank, create: api.createDose }, en);
    edit.set({ units: "4" });
    await edit.save(behind<Dose>().after);
    expect(edit.state()).toMatchObject({ error: en("errorOffline"), canSave: true });
    edit.set({ units: "5" });
    await edit.save(behind<Dose>().after);

    const other = openEdit(doseRecord("en"), { blank, create: api.createDose }, en);
    other.set({ units: "4" });
    await other.save(behind<Dose>().after);

    const names = asked.map((address) => new URL(address, "https://sugary").searchParams.get("id"));
    expect(names[0]).toMatch(/^[0-9a-f-]{36}$/);
    expect(names[1]).toBe(names[0]);
    expect(names[2]).not.toBe(names[0]);
  });

  it("can be saved as it opened, and is made with everything it says", async () => {
    const { told, after } = behind<Dose>();
    const create = vi.fn(async () => dose);
    const edit = openEdit(doseRecord("en"), { blank, create }, en);
    expect(edit.state()).toMatchObject({ record: null, changed: false, canSave: true });

    edit.set({ units: "4,5" });
    expect(edit.state().changed).toBe(true);
    await edit.save(after);
    expect(create).toHaveBeenCalledWith(
      { takenAt: new Date("2026-11-05T09:00").toISOString(), units: 4.5, kind: "rapid", note: null, mealIds: [] },
      expect.any(String),
    );
    expect(told.saved).toEqual([dose]);
  });
});

// Food, recipe and meal sheets delete what they show themselves.
describe("anything else a sheet asks of the server", () => {
  it("is waited for and its failure said as a save's is", async () => {
    const edit = openEdit(dayRecord, { record: day }, en);
    const saved = vi.fn();
    const running = edit.run(async () => "deleted", { saved });
    expect(edit.state().busy).toBe(true);
    await running;
    expect(saved).toHaveBeenCalledWith("deleted");
    expect(edit.state().busy).toBe(false);

    await edit.run(() => Promise.reject(new Error("no")), { saved, said: () => "It could not be read" });
    expect(edit.state()).toMatchObject({ busy: false, error: "It could not be read" });
    expect(saved).toHaveBeenCalledTimes(1);
  });

  // A food deleted from a pantry that had not heard of the recipe her other phone made with it.
  it("has the list behind read again when her log changed meanwhile", async () => {
    const edit = openEdit(dayRecord, { record: day }, es);
    const [saved, reread] = [vi.fn(), vi.fn(async (_refused: unknown) => {})];
    refuseBy("food-in-use", {}, 409);
    await edit.run(() => api.deleteFood("f1"), { saved, reread });

    expect(edit.state().error).toBe(es("foodInRecipe"));
    expect(reread).toHaveBeenCalledTimes(1);
    expect(saved).not.toHaveBeenCalled();
  });
});

// A walk started, the next pen, a period put back: something new, with one tap and no sheet.
describe("something new made with one tap", () => {
  const walk: Exercise = { id: "e1", kind: "walk", name: null, startedAt: "2026-11-05T17:20:37+00:00", endedAt: null, note: null };
  const start = () => api.createExercise({ kind: "walk", name: null, startedAt: walk.startedAt, endedAt: null, note: null });

  it("is handed over as the server kept it", async () => {
    const { after, told, reread } = behind<Exercise>();
    answer(201, walk);
    expect(await askNow(start(), en, after)).toBeNull();
    expect(told.saved).toEqual([walk]);
    expect(reread).not.toHaveBeenCalled();
  });

  it("is refused with what is in its way, and the list behind is read again", async () => {
    const { after, told, reread } = behind<Exercise>();
    const since = "2026-11-05T17:20:37+00:00";
    refuseBy("session-running", { since });
    expect(await askNow(start(), es, after)).toBe(es("exerciseAlreadyRunning", { since: formatDayTime(since, "es") }));
    expect(reread).toHaveBeenCalledTimes(1);
    expect(told.saved).toEqual([]);
  });
});

// An outcome noted from the pending card, a walk stopped, her sex told: one tap, and no sheet.
describe("a change made with one tap", () => {
  const meal: Meal = {
    id: "m1",
    eatenAt: "2026-11-05T14:05:32+00:00",
    notes: null,
    outcome: "unknown",
    hasPhoto: false,
    firstEstimate: null,
    items: [],
    doses: [],
  };

  it("sends the record with that change alone, and hands over what the server kept", async () => {
    const { told, after } = behind<Meal>();
    answer(200, { ...meal, outcome: "high", notes: "two bowls" });
    expect(await changeNow(mealRecord, meal, { outcome: "high" }, en, after)).toBeNull();

    const recorded = { eatenAt: meal.eatenAt, notes: null, outcome: "unknown", photo: null, firstEstimate: null, items: [] };
    expect(sent).toEqual([{ ...recorded, outcome: "high", loaded: recorded }]);
    expect(told.saved).toEqual([{ ...meal, outcome: "high", notes: "two bowls" }]);
  });

  // Her profile was read as the app opened and never again: every later save was refused as the first.
  it("hands over the record as it is now when that changed elsewhere, so the next one goes through", async () => {
    const { told, after } = behind<Profile>();
    const profile: Profile = { sex: null, diabetesType: null, diagnosedOn: null, bornOn: null };
    const now: Profile = { ...profile, diabetesType: "lada" };
    refuse(now);

    expect(await changeNow(profileRecord, profile, { diabetesType: "type1" }, es, after)).toBe(es("errorChangedElsewhere"));
    expect(told).toEqual({ saved: [], elsewhere: [now] });
  });

  it("says what else went wrong", async () => {
    const { told, after } = behind<Meal>();
    expect(await changeNow(mealRecord, meal, { outcome: "low" }, en, after)).toBe(en("errorOffline"));
    answer(404);
    expect(await changeNow(mealRecord, meal, { outcome: "low" }, en, after)).toBe(en("errorDeletedElsewhere"));
    expect(told).toEqual({ saved: [], elsewhere: [null] });
  });
});
