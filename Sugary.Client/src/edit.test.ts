import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { changeNow, openEdit, type After } from "./edit";
import { translator } from "./i18n";
import { dayRecord, doseRecord, mealRecord, periodRecord, profileRecord } from "./records";
import type { DayNote, Dose, Meal, Profile } from "./types";

const en = translator("en");
const es = translator("es");

// The server as the app hears it: each answer in turn, and every body it was sent.
const answers: (() => Response)[] = [];
const sent: Record<string, unknown>[] = [];
const answer = (status: number, body?: unknown) =>
  answers.push(() => new Response(body === undefined ? null : JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));
const refuse = (current: unknown) => answer(409, { title: "Conflict", detail: "Changed elsewhere", current });

beforeEach(() => {
  answers.length = 0;
  sent.length = 0;
  vi.stubGlobal("fetch", async (_url: string, init: RequestInit) => {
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
  const after: After<R> = { saved: (record) => told.saved.push(record), elsewhere: (now) => told.elsewhere.push(now) };
  return { told, after };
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
    await edit.save(behind<typeof period>().after as never);
    expect(sent[0]).toEqual({ start: "2026-11-02", end: "2026-11-05", loaded: { start: "2026-11-01", end: null } });
  });

  it("says a refusal in the words the sheet has for it, or leaves them to the sheet", async () => {
    const edit = openEdit(dayRecord, { record: day }, en);
    edit.set({ text: "better" });
    answer(400, { detail: "no" });
    await edit.save({ ...behind<DayNote>().after, said: async () => "Those days clash" });
    expect(edit.state().error).toBe("Those days clash");

    answer(400, { detail: "no" });
    await edit.save({ ...behind<DayNote>().after, said: () => null });
    expect(edit.state()).toMatchObject({ error: null, busy: false });
  });
});

describe("a record not saved yet", () => {
  const blank = { kind: "rapid" as const, units: "", when: "2026-11-05T09:00", note: "", mealIds: [] };

  it("can be saved as it opened, and is made with everything it says", async () => {
    const { told, after } = behind<Dose>();
    const create = vi.fn(async () => dose);
    const edit = openEdit(doseRecord("en"), { blank, create }, en);
    expect(edit.state()).toMatchObject({ record: null, changed: false, canSave: true });

    edit.set({ units: "4,5" });
    expect(edit.state().changed).toBe(true);
    await edit.save(after);
    expect(create).toHaveBeenCalledWith({
      takenAt: new Date("2026-11-05T09:00").toISOString(),
      units: 4.5,
      kind: "rapid",
      note: null,
      mealIds: [],
    });
    expect(told.saved).toEqual([dose]);
  });
});

// Food, recipe and meal sheets delete what they show themselves.
describe("anything else a sheet asks of the server", () => {
  it("is waited for and its failure said as a save's is", async () => {
    const edit = openEdit(dayRecord, { record: day }, en);
    const done = vi.fn();
    const running = edit.run(async () => "deleted", done);
    expect(edit.state().busy).toBe(true);
    await running;
    expect(done).toHaveBeenCalledWith("deleted");
    expect(edit.state().busy).toBe(false);

    await edit.run(() => Promise.reject(new Error("no")), done, () => "It is in a recipe");
    expect(edit.state()).toMatchObject({ busy: false, error: "It is in a recipe" });
    expect(done).toHaveBeenCalledTimes(1);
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
