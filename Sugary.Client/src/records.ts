import { api } from "./api";
import { readBlood, restoredReading, typedBlood } from "./blood";
import { fromLogged, parseAmount, toMealItem } from "./carbs";
import { kept } from "./days";
import { readUnits, restored } from "./dose";
import type { Editable, Saveable } from "./edit";
import { factsOf } from "./errors";
import { endFrom, readMinutes, restored as restoredSession, sessionMinutes } from "./exercise";
import { originOf, sourceFor, type Origin } from "./foods";
import { formatUnits, toLocalInput } from "./format";
import { rangeDraft, type RangeDraft } from "./glucose";
import type { Language } from "./i18n";
import { parseValue } from "./profile";
import { readDraft, type RecipeDraft } from "./recipes";
import type {
  BloodReading,
  DayEntry,
  DayNote,
  Dose,
  DoseKind,
  DraftItem,
  Exercise,
  ExerciseKind,
  Food,
  GlucoseLink,
  GlucoseSettings,
  GlucoseUnit,
  Meal,
  Measurement,
  MeasurementKind,
  Outcome,
  Pen,
  Period,
  Profile,
  Recipe,
  SaveBloodReading,
  SaveDose,
  SaveExercise,
  SaveFood,
  SaveMeal,
  SaveMeasurement,
  SavePen,
  SavePeriod,
  SaveRecipe,
  Unit,
} from "./types";

// Every record she can open and change: how its sheet shows it, what the sheet's fields say, and how it
// is saved (edit.ts). A number not typed yet reads as none (NaN) and a time as empty: the sheet holds
// its save for them.

const instant = (when: string) => (when ? new Date(when).toISOString() : "");
const number = (read: unknown) => (typeof read === "number" ? read : Number.NaN);
const words = (text: string) => text.trim() || null;

export interface MealFields {
  when: string;
  outcome: Outcome;
  notes: string;
  items: DraftItem[];
}

export const mealRecord: Editable<Meal, MealFields, SaveMeal> = {
  recorded: ({ eatenAt, notes, outcome, firstEstimate, items }) => ({ eatenAt, notes, outcome, photo: null, firstEstimate, items }),
  shown: ({ eatenAt, notes, outcome, items }) => ({
    when: toLocalInput(eatenAt),
    outcome,
    notes: notes ?? "",
    items: items.map(fromLogged),
  }),
  // A time she emptied is the one it had: a meal is never without one.
  read: ({ when, outcome, notes, items }, meal) => ({
    eatenAt: instant(when || toLocalInput(meal!.eatenAt)),
    notes: words(notes),
    outcome,
    photo: null,
    firstEstimate: meal!.firstEstimate,
    items: items.map(toMealItem),
  }),
  update: (meal, body, loaded) => api.updateMeal(meal.id, body, loaded),
};

export interface DoseFields {
  units: string;
  kind: DoseKind;
  when: string;
  note: string;
  mealIds: string[];
}

export const doseRecord = (language: Language): Editable<Dose, DoseFields, SaveDose> => ({
  recorded: restored,
  shown: ({ takenAt, units, kind, note, mealIds }) => ({
    units: formatUnits(units, language),
    kind,
    when: toLocalInput(takenAt),
    note: note ?? "",
    mealIds,
  }),
  read: ({ units, kind, when, note, mealIds }) => ({
    takenAt: instant(when),
    units: number(readUnits(units)),
    kind,
    note: words(note),
    mealIds,
  }),
  update: (dose, body, loaded) => api.updateDose(dose.id, body, loaded),
});

// A dose deleted, saved again with every value she recorded. A meal it was for may be gone by now, deleted from
// another phone: what she injected outlives it, so the dose goes back for the meals there still are.
export async function putDoseBack(dose: Dose, id: string): Promise<Dose> {
  try {
    return await api.createDose(restored(dose), id);
  } catch (failure) {
    const gone = factsOf(failure, "meal-gone")?.mealIds ?? [];
    const mealIds = dose.mealIds.filter((meal) => !gone.includes(meal));
    if (mealIds.length === dose.mealIds.length) {
      throw failure;
    }
    return putDoseBack({ ...dose, mealIds }, id);
  }
}

export interface ExerciseFields {
  kind: ExerciseKind;
  name: string;
  when: string;
  minutes: string;
  note: string;
}

export const exerciseRecord: Editable<Exercise, ExerciseFields, SaveExercise> = {
  recorded: restoredSession,
  shown: (session) => ({
    kind: session.kind,
    name: session.name ?? "",
    when: toLocalInput(session.startedAt),
    minutes: sessionMinutes(session)?.toString() ?? "",
    note: session.note ?? "",
  }),
  // The end is counted from the start as recorded, its seconds too, or a session given 45 minutes would
  // be kept as 44 and some. No minutes: it goes on.
  read: ({ kind, name, when, minutes, note }, session) => {
    const startedAt = session && when === toLocalInput(session.startedAt) ? session.startedAt : instant(when);
    const length = readMinutes(minutes);
    return {
      kind,
      name: kind === "other" ? name.trim() : null,
      startedAt,
      endedAt: typeof length === "number" && startedAt ? endFrom(startedAt, length) : null,
      note: words(note),
    };
  },
  update: (session, body, loaded) => api.updateExercise(session.id, body, loaded),
};

export interface BloodFields {
  value: string;
  when: string;
  note: string;
}

export const bloodRecord = (unit: GlucoseUnit): Editable<BloodReading, BloodFields, SaveBloodReading> => ({
  recorded: restoredReading,
  shown: ({ mgPerDl, measuredAt, note }) => ({ value: typedBlood(mgPerDl, unit), when: toLocalInput(measuredAt), note: note ?? "" }),
  read: ({ value, when, note }) => ({ mgPerDl: number(readBlood(value, unit)), measuredAt: instant(when), note: words(note) }),
  update: (reading, body, loaded) => api.updateBloodReading(reading.id, body, loaded),
});

export interface PenFields {
  kind: DoseKind;
  insulin: string;
  openedOn: string;
  days: string;
}

export const penRecord: Editable<Pen, PenFields, SavePen> = {
  recorded: ({ kind, insulin, openedOn, days }) => ({ kind, insulin, openedOn, days }),
  shown: ({ kind, insulin, openedOn, days }) => ({ kind, insulin, openedOn, days: String(days) }),
  read: ({ kind, insulin, openedOn, days }) => ({ kind, insulin: insulin.trim(), openedOn, days: Number(days) }),
  update: (pen, body, loaded) => api.updatePen(pen.id, body, loaded),
};

export interface PeriodFields {
  start: string;
  // Kept while it is going too, for her to come back to.
  end: string;
  ongoing: boolean;
}

// Days as the period sheet's fields: one still going offers today as its end.
export const periodFields = ({ start, end }: SavePeriod, today: string): PeriodFields => ({
  start,
  end: end ?? today,
  ongoing: end === null,
});

export const periodRecord = (today: string): Editable<Period, PeriodFields, SavePeriod> => ({
  recorded: ({ start, end }) => ({ start, end }),
  shown: (period) => periodFields(period, today),
  read: ({ start, end, ongoing }) => ({ start, end: ongoing ? null : end }),
  update: (period, body, loaded) => api.updatePeriod(period.id, body, loaded),
});

// A day is there to be written whether or not anything was said of it.
export const dayRecord: Editable<DayNote, DayEntry, DayEntry> = {
  recorded: kept,
  shown: kept,
  read: kept,
  update: ({ day }, body, loaded) => api.setDayNote(day, body, loaded),
};

export interface MeasurementFields {
  kind: MeasurementKind;
  on: string;
  value: string;
}

export const measurementRecord = (language: Language): Editable<Measurement, MeasurementFields, SaveMeasurement> => ({
  recorded: ({ kind, on, value }) => ({ kind, on, value }),
  shown: ({ kind, on, value }) => ({ kind, on, value: formatUnits(value, language) }),
  read: ({ kind, on, value }) => ({ kind, on, value: number(parseValue(value)) }),
  update: (measurement, body, loaded) => api.updateMeasurement(measurement.id, body, loaded),
});

// Each field saved as she changes it, with no sheet.
export const profileRecord: Saveable<Profile, Profile> = {
  recorded: ({ sex, diabetesType, diagnosedOn, bornOn }) => ({ sex, diabetesType, diagnosedOn, bornOn }),
  update: (_, body, loaded) => api.saveProfile(body, loaded),
};

export const rangeRecord: Editable<GlucoseLink, RangeDraft, GlucoseSettings> = {
  recorded: ({ unit, targetLow, targetHigh }) => ({ unit, targetLow, targetHigh }),
  shown: ({ unit, targetLow, targetHigh }) => rangeDraft(targetLow, targetHigh, unit),
  read: ({ unit, low, high }) => ({ unit, targetLow: low, targetHigh: high }),
  update: (_, body, loaded) => api.saveGlucoseSettings(body, loaded),
};

export interface FoodFields {
  name: string;
  byWeight: boolean;
  unit: Unit;
  density: string;
  portion: string;
  portionCarbs: string;
  // Where the numbers came from, which a pack read into a new food replaces.
  origin: Origin;
}

export const blankFood: FoodFields = {
  name: "",
  byWeight: true,
  unit: "g",
  density: "",
  portion: "",
  portionCarbs: "",
  origin: originOf(null),
};

export const foodRecord: Editable<Food, FoodFields, SaveFood> = {
  recorded: ({ name, carbsPer100g, unit, portionGrams, portionCarbs, barcode, source }) => ({
    name,
    carbsPer100g,
    unit,
    portionGrams,
    portionCarbs,
    barcode,
    source,
  }),
  shown: (food) => ({
    name: food.name,
    byWeight: food.carbsPer100g !== null,
    unit: food.unit,
    density: food.carbsPer100g?.toString() ?? "",
    portion: food.portionGrams?.toString() ?? "",
    portionCarbs: food.portionCarbs?.toString() ?? "",
    origin: originOf(food),
  }),
  read: ({ name, byWeight, unit, density, portion, portionCarbs, origin }) => {
    const [per100, fixed] = [parseAmount(density), parseAmount(portionCarbs)];
    return {
      name: name.trim(),
      carbsPer100g: byWeight ? per100 : null,
      unit: byWeight ? unit : "g",
      portionGrams: byWeight ? parseAmount(portion) : null,
      portionCarbs: byWeight ? null : fixed,
      barcode: origin.barcode,
      source: sourceFor(origin, byWeight, per100, fixed),
    };
  },
  update: (food, body, loaded) => api.updateFood(food.id, body, loaded),
};

export const blankRecipe: RecipeDraft = { name: "", rows: [], byWeight: true, cooked: "", servings: "" };

export const recipeRecord: Editable<Recipe, RecipeDraft, SaveRecipe> = {
  recorded: ({ name, cookedGrams, servings, ingredients }) => ({
    name,
    cookedGrams,
    servings,
    ingredients: ingredients.map(({ foodId, amount }) => ({ foodId, amount })),
  }),
  shown: ({ name, cookedGrams, servings, ingredients }) => ({
    name,
    rows: ingredients.map(({ foodId, amount }, index) => ({ key: String(index), foodId, amount: String(amount) })),
    byWeight: cookedGrams !== null,
    cooked: cookedGrams?.toString() ?? "",
    servings: servings?.toString() ?? "",
  }),
  read: (draft) => readDraft(draft).recipe,
  update: (recipe, body, loaded) => api.updateRecipe(recipe.id, body, loaded),
};
