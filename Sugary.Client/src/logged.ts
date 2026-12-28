import { api } from "./api";
import type { BloodReading, Dose, Exercise, Meal } from "./types";

// What the Log shows: her meals a page at a time, newest first, and beside them every dose, session and blood
// reading of the days those meals span.
export interface Logged {
  meals: readonly Meal[];
  doses: readonly Dose[];
  sessions: readonly Exercise[];
  readings: readonly BloodReading[];
  // There are older meals than these.
  more: boolean;
}

// What is shown now, which a change of hers may have made something else by the time an answer arrives.
export type Held = { readonly current: Pick<Logged, "meals" | "more"> };

const PAGE = 50;

// The start of the phone's day a meal was eaten on, so the doses of that whole day are shown with it.
function startOfDay(iso: string): string {
  const date = new Date(iso);
  return new Date(date.getFullYear(), date.getMonth(), date.getDate()).toISOString();
}

// With no older meals left, all there is of the rest: a dose may be older than any meal.
async function withTheRest(meals: readonly Meal[], more: boolean, oldest = meals.at(-1)): Promise<Logged> {
  const since = more && oldest ? startOfDay(oldest.eatenAt) : null;
  const [doses, sessions, readings] = await Promise.all([
    api.allDoses(since),
    api.allExercise(since),
    api.allBloodReadings(since),
  ]);
  return { meals, doses, sessions, readings, more };
}

// A page more of it, older than what is shown, and what is shown as it is now: by when they were eaten, as a count of
// them says nothing of where they end once one was noted or deleted elsewhere.
export async function readOlder(held: Held): Promise<Logged> {
  const oldest = held.current.meals.at(-1);
  const [shown, page] = oldest
    ? await Promise.all([api.allMeals(oldest.eatenAt), api.mealsBefore(oldest.eatenAt, PAGE)])
    : [[], await api.meals(0, PAGE)];
  return withTheRest([...shown, ...page], page.length === PAGE);
}

// As much of it as is shown, as it is now; or its first page. Never less, which would take away the place she is at.
export async function readAgain(held: Held): Promise<Logged> {
  const { meals, more } = held.current;
  const oldest = meals.at(-1);
  if (!oldest) {
    return readOlder(held);
  }
  return withTheRest(await api.allMeals(more ? oldest.eatenAt : null), more, oldest);
}
