import type { StringKey } from "./i18n";

// Every table the server exports (ExportEndpoints), under the name Settings gives it.
export const EXPORTS = [
  { table: "meals", label: "exportMeals" },
  { table: "items", label: "exportItems" },
  { table: "doses", label: "exportDoses" },
  { table: "dose-meals", label: "exportDoseMeals" },
  { table: "exercise", label: "exportExercise" },
  { table: "blood-readings", label: "exportBloodReadings" },
  { table: "periods", label: "exportPeriods" },
  { table: "day-notes", label: "exportDayNotes" },
  { table: "foods", label: "exportFoods" },
  { table: "profile", label: "exportProfile" },
  { table: "heights", label: "exportHeights" },
  { table: "weights", label: "exportWeights" },
  { table: "pens", label: "exportPens" },
] as const satisfies readonly { table: string; label: StringKey }[];

export type ExportTable = (typeof EXPORTS)[number]["table"];
