import { shownTotal } from "./carbs";
import { MAX_HOURS } from "./exercise";
import type { Entry } from "./log";
import type { Exercise } from "./types";

// What she logged, drawn over her glucose: where each thing stands and how large it is. It says what
// she recorded and when, side by side with her curve, and never works anything out from the two.

const HOUR = 3_600_000;

// The least a full-height bar stands for, so a lone snack or a lone unit is never drawn as if it were
// a large one. Past them the period's largest is full height.
const FULL_CARBS = 100;
const FULL_UNITS = 10;

// As many of what she points at as the line over the chart has room for.
const MOST_POINTED = 3;

export interface Window {
  from: number;
  to: number;
}

// When a session was going. One still running has reached `now`, or the longest a session can be: past
// that its stop was forgotten, and the hours since are not exercise.
export function sessionSpan(session: Exercise, now: number): Window {
  const from = Date.parse(session.startedAt);
  return { from, to: session.endedAt === null ? Math.min(now, from + MAX_HOURS * HOUR) : Date.parse(session.endedAt) };
}

const spanOf = (entry: Entry, now: number): Window =>
  entry.type === "exercise" ? sessionSpan(entry.session, now) : { from: entry.at, to: entry.at };

// What was logged in a period; a session counts from any part of it.
export function entriesIn(entries: readonly Entry[], from: number, to: number): Entry[] {
  return entries.filter((entry) => {
    const span = spanOf(entry, to);
    return span.from <= to && span.to >= from;
  });
}

export interface Bar {
  id: string;
  x: number;
  // Grams of carbs, or units of insulin.
  value: number;
  // The share of a full-height bar it is drawn at.
  size: number;
}

export interface Marks {
  carbs: Bar[];
  rapid: Bar[];
  basal: { id: string; x: number }[];
  exercise: { id: string; x: number; width: number }[];
}

const sized = (bars: readonly Omit<Bar, "size">[], full: number): Bar[] => {
  const tallest = Math.max(full, ...bars.map((bar) => bar.value));
  return bars.map((bar) => ({ ...bar, size: bar.value / tallest }));
};

// The period's entries as marks across `width`.
export function marksOf(entries: readonly Entry[], { from, to, width }: Window & { width: number }): Marks {
  const x = (at: number) => ((at - from) / (to - from)) * width;
  const within = entriesIn(entries, from, to);
  const meals = within.flatMap((entry) =>
    entry.type === "meal" ? [{ id: entry.id, x: x(entry.at), value: shownTotal(entry.meal.items).best }] : [],
  );
  const doses = within.flatMap((entry) => (entry.type === "dose" ? [entry.dose] : []));
  const at = (takenAt: string) => x(Date.parse(takenAt));
  return {
    carbs: sized(meals, FULL_CARBS),
    rapid: sized(
      doses.filter((dose) => dose.kind === "rapid").map((dose) => ({ id: dose.id, x: at(dose.takenAt), value: dose.units })),
      FULL_UNITS,
    ),
    basal: doses.filter((dose) => dose.kind === "basal").map((dose) => ({ id: dose.id, x: at(dose.takenAt) })),
    exercise: within.flatMap((entry) => {
      if (entry.type !== "exercise") {
        return [];
      }
      const span = sessionSpan(entry.session, to);
      const start = x(Math.max(from, span.from));
      return [{ id: entry.id, x: start, width: x(Math.min(to, span.to)) - start }];
    }),
  };
}

// How wide a bar is drawn: a readable one over a day, thinner as more days share the same width.
export const barWidth = (width: number, days: number) => Math.min(8, Math.max(1.5, width / (days * 8)));

// What was logged within `reach` of the time she points at, the closest first; a session is at no
// distance anywhere along it.
export function pointed(entries: readonly Entry[], at: number, reach: number, now: number): Entry[] {
  return entries
    .map((entry) => {
      const span = spanOf(entry, now);
      return { entry, distance: Math.max(0, span.from - at, at - span.to) };
    })
    .filter(({ distance }) => distance <= reach)
    .toSorted((a, b) => a.distance - b.distance)
    .slice(0, MOST_POINTED)
    .map(({ entry }) => entry);
}

export interface Label {
  id: string;
  // Its middle, its line and its width, as drawn.
  x: number;
  y: number;
  width: number;
  value: number;
}

const LABEL_HEIGHT = 12;
const LABEL_GAP = 3;

// The labels that fit, each kept inside the chart, the larger value winning where two would overlap.
// One left out is still read by pointing at its bar, and in the list under the chart.
export function fitLabels(labels: readonly Label[], chartWidth: number): Label[] {
  return labels
    .map((label) => ({ ...label, x: Math.min(chartWidth - label.width / 2, Math.max(label.width / 2, label.x)) }))
    .toSorted((a, b) => b.value - a.value)
    .reduce<Label[]>(
      (kept, label) =>
        kept.some(
          (other) =>
            Math.abs(other.x - label.x) < (other.width + label.width) / 2 + LABEL_GAP &&
            Math.abs(other.y - label.y) < LABEL_HEIGHT,
        )
          ? kept
          : [...kept, label],
      [],
    );
}

// In hours: whole parts of a day, then whole days and weeks.
const STEPS = [1, 2, 3, 4, 6, 12, 24, 48, 7 * 24, 14 * 24, 28 * 24];

// The times to name along a period, at most `most`: whole hours, or midnights, of the phone's own clock.
// Counted from the midnight before it, so a step over a clock change still lands on the hour.
export function timeTicks(from: number, to: number, most: number): number[] {
  const start = new Date(from);
  const [year, month, day] = [start.getFullYear(), start.getMonth(), start.getDate()];
  const every = (hours: number) =>
    Array.from({ length: Math.ceil((to - from) / HOUR / hours + 24 / hours) + 1 }, (_, step) =>
      new Date(year, month, day, step * hours).getTime(),
    ).filter((tick) => tick > from && tick < to);
  return STEPS.map(every).find((ticks) => ticks.length <= most) ?? [];
}
