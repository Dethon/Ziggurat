import { MMOL_FACTOR } from "./glucose";
import type { BloodReading, GlucoseUnit, SaveBloodReading } from "./types";

// A meter's own range, as the server holds it: under it a meter shows LO and over it HI.
const LOWEST = 20;
const HIGHEST = 600;
export const MAX_NOTE = 200;

export type BloodProblem = "bloodMissing" | "bloodNotANumber" | "bloodOutOfRange";

// mmol/L is kept as mg/dL to a tenth, close enough that it reads back as the digit she typed.
const asMgPerDl = (value: number, unit: GlucoseUnit) =>
  unit === "mmol" ? Math.round(value * MMOL_FACTOR * 10) / 10 : value;

// What she typed, in her unit, as the mg/dL the log keeps; or why it is not a reading.
export function readBlood(text: string, unit: GlucoseUnit): number | BloodProblem {
  const typed = text.trim();
  if (typed === "") {
    return "bloodMissing";
  }
  if (!/^\d+(?:[.,]\d*)?$/.test(typed)) {
    return "bloodNotANumber";
  }
  const mgPerDl = asMgPerDl(Number(typed.replace(",", ".")), unit);
  return mgPerDl >= LOWEST && mgPerDl <= HIGHEST ? mgPerDl : "bloodOutOfRange";
}

// The range said in her unit, as far as readBlood keeps it: 1.1 mmol/L is under 20 mg/dL.
export function bloodBounds(unit: GlucoseUnit): { low: string; high: string } {
  return unit === "mmol"
    ? { low: (Math.ceil((LOWEST / MMOL_FACTOR) * 10) / 10).toFixed(1), high: (Math.floor((HIGHEST / MMOL_FACTOR) * 10) / 10).toFixed(1) }
    : { low: String(LOWEST), high: String(HIGHEST) };
}

// The few minutes the server lets a phone's clock run ahead of its own.
const FUTURE_SLACK = 5 * 60_000;

// Whether the server would refuse the time as in the future: said on the sheet, in her language.
export const inFuture = (when: string, now = new Date()) => Date.parse(when) > now.getTime() + FUTURE_SLACK;

// What the field shows for a recorded reading: mg/dL whole, mmol/L to one decimal.
export const typedBlood = (mgPerDl: number, unit: GlucoseUnit) =>
  unit === "mmol" ? (mgPerDl / MMOL_FACTOR).toFixed(1) : String(Math.round(mgPerDl));

export const restoredReading = ({ mgPerDl, measuredAt, note }: BloodReading): SaveBloodReading => ({ mgPerDl, measuredAt, note });
