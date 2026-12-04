import type { Meal, Outcome } from "../../types";

// The outcomes she can note, low to high: the pending cards and the meal's sheet offer them alike.
export const RECORDED: Exclude<Outcome, "unknown">[] = ["low", "inRange", "high"];

export const asSaved = (meal: Meal, outcome: Outcome) => ({
  eatenAt: meal.eatenAt,
  notes: meal.notes,
  outcome,
  photo: null,
  firstEstimate: meal.firstEstimate,
  items: meal.items,
});
