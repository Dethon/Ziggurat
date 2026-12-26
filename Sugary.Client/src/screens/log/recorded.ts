import type { Outcome } from "../../types";

// The outcomes she can note, low to high: the pending cards and the meal's sheet offer them alike.
export const RECORDED: Exclude<Outcome, "unknown">[] = ["low", "inRange", "high"];
