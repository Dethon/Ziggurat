import { shownTotal } from "./carbs";
import { MAX_HOURS } from "./exercise";
import type { Frame, XY } from "./glucose";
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

// The longest period it is drawn over, in days: past it the bars are closer together than they are wide.
// The list under the chart holds every period.
export const LONGEST_DRAWN = 14;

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

// The curve and the log are asked for the same period a moment apart.
const ASKED_APART = 60_000;

// Whether a log read since `logFrom` says everything a curve starting at `curveFrom` shows. One read for
// a shorter period would show the days before it with nothing logged in them.
export const reaches = (logFrom: string, curveFrom: string) =>
  Date.parse(logFrom) <= Date.parse(curveFrom) + ASKED_APART;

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

export interface Pearl extends XY {
  id: string;
}

// Her blood readings of the period, each where it stands on the curve's own scale, so a low the sensor
// missed reads as the gap between the pearl and the line. One beyond the chart is held at its edge, as
// the line is.
export function pearlsOf(entries: readonly Entry[], frame: Frame): Pearl[] {
  const { from, to, width, height, low, high } = frame;
  return entriesIn(entries, from, to).flatMap((entry) =>
    entry.type === "blood"
      ? [
          {
            id: entry.id,
            x: ((entry.at - from) / (to - from)) * width,
            y: ((high - Math.min(high, Math.max(low, entry.reading.mgPerDl))) / (high - low)) * height,
          },
        ]
      : [],
  );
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

export interface Box {
  left: number;
  right: number;
  top: number;
  bottom: number;
}

// Where the curve runs, a box a step: each holds the whole rise or fall between two readings.
export const runBoxes = (runs: readonly (readonly XY[])[]): Box[] =>
  runs.flatMap((run) =>
    (run.length === 1 ? [run[0]] : run.slice(0, -1)).map((from, step) => {
      const to = run[step + 1] ?? from;
      return { left: from.x, right: to.x, top: Math.min(from.y, to.y), bottom: Math.max(from.y, to.y) };
    }),
  );

export interface Label {
  id: string;
  kind: string;
  width: number;
  value: number;
  // Where its middle may go, the best first.
  spots: readonly XY[];
}

export interface Placed extends XY {
  id: string;
}

const LABEL_HEIGHT = 12;
const LABEL_GAP = 1.5;
// The share of a kind's bars that must have their amount, or none has: a few would say which fitted,
// not which matter.
const ENOUGH_LABELLED = 0.6;

// The labels that fit inside the chart without touching one another or what is `taken`: the curve, whose
// every reading must be seen, and the bars. The larger value has first pick. One left out is still read
// by pointing at its bar, and in the list under the chart.
export function placeLabels(labels: readonly Label[], taken: readonly Box[], chartWidth: number): Placed[] {
  const { placed } = labels
    .toSorted((a, b) => b.value - a.value)
    .reduce<{ placed: (Placed & { kind: string })[]; boxes: Box[] }>(
      (so, label) => {
        const half = label.width / 2;
        const fit = label.spots
          .map(({ x, y }) => ({ x: Math.min(chartWidth - half, Math.max(half, x)), y }))
          .map((spot) => ({
            spot,
            box: {
              left: spot.x - half - LABEL_GAP,
              right: spot.x + half + LABEL_GAP,
              top: spot.y - LABEL_HEIGHT / 2,
              bottom: spot.y + LABEL_HEIGHT / 2,
            },
          }))
          .find(({ box }) => !taken.some((other) => overlap(box, other)) && !so.boxes.some((other) => overlap(box, other)));
        if (fit) {
          so.placed.push({ id: label.id, kind: label.kind, ...fit.spot });
          so.boxes.push(fit.box);
        }
        return so;
      },
      { placed: [], boxes: [] },
    );
  const of = (list: readonly { kind: string }[], kind: string) => list.filter((label) => label.kind === kind).length;
  return placed
    .filter(({ kind }) => of(placed, kind) >= ENOUGH_LABELLED * of(labels, kind))
    .map(({ id, x, y }) => ({ id, x, y }));
}

const overlap = (a: Box, b: Box) => a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom;

// About how wide a letter of the chart's words is, in its own units.
export const LETTER = 6.2;
// Where a word inside the plot is anchored, in from its end; how far its figures rise over its baseline
// and drop under it; how far its tag reaches past them; and how clear of a line or another tag it stays.
export const WORD_X = 4;
const WORD_RISE = 8;
const WORD_FOOT = 1;
const TAG_PAD = { x: 3, y: 2 };
const WORD_CLEAR = 2;

// A tag's baseline for it to sit just over a line at `line`, and to sit centred on one.
export const baselineOver = (line: number) => line - WORD_CLEAR - TAG_PAD.y - WORD_FOOT;
export const baselineOn = (line: number) => line + (WORD_RISE - WORD_FOOT) / 2;

// The tag behind a word set inside the plot, for letters `wide` across anchored at `x` by their start, or
// by their end (`end`), with their baseline at `y`.
export function tagBox({ x, y, end }: { x: number; y: number; end: boolean }, wide: number): Box {
  const start = end ? x - wide : x;
  return {
    left: start - TAG_PAD.x,
    right: start + wide + TAG_PAD.x,
    top: y - WORD_RISE - TAG_PAD.y,
    bottom: y + WORD_FOOT + TAG_PAD.y,
  };
}

export interface ScaleWord {
  text: string;
  // Its baseline, in the plot's units from its top.
  y: number;
}

export interface PlacedWord extends ScaleWord {
  // Where it is anchored: its start at the plot's left end, or its end (`end`) at its right end.
  x: number;
  end: boolean;
  // No place for it was clear of the curve, so its tag is drawn over it: the scale must still be read.
  overCurve: boolean;
  box: Box;
}

// A phone's chart has no gutter for its scale, so its words are set inside the plot on tags (`box`, what
// is kept clear), under the line: the top's under the top, the high edge's over its line and the low
// edge's under its, outside her band, all at the left. An edge's goes to the other side of its line where
// the curve runs through the first, then to the right end, outside her band first; where the curve runs
// through every place, it is drawn over the curve at the left, on the side of its line inside her band.
// The high edge's goes under its line when the top leaves no room over it, the low edge's over its line
// when the floor leaves none under it. The top's goes to the right end when it would touch an edge's at
// the left, and is left out when at both.
export function scaleWords(
  top: string,
  high: ScaleWord,
  low: ScaleWord,
  plot: { width: number; floor: number },
  curve: readonly Box[],
): PlacedWord[] {
  const at = (text: string, y: number, end: boolean): PlacedWord => {
    const x = end ? plot.width - WORD_X : WORD_X;
    return { text, x, y, end, overCurve: false, box: tagBox({ x, y, end }, text.length * LETTER) };
  };
  const over = ({ text, y }: ScaleWord, end: boolean) => at(text, baselineOver(y), end);
  const under = ({ text, y }: ScaleWord, end: boolean) => at(text, y + WORD_CLEAR + TAG_PAD.y + WORD_RISE, end);
  const inPlot = (word: PlacedWord) => word.box.top >= 0 && word.box.bottom + WORD_CLEAR <= plot.floor;
  const clear = (word: PlacedWord, of: readonly Box[]) => !of.some((other) => overlap(word.box, other));
  const near = (words: readonly PlacedWord[]) => words.map(({ box }) => grown(box, WORD_CLEAR));
  // The first place clear of the curve and of the words already set; else, over the curve, the place
  // `crossing` names (the side of its line inside her band, so its tag covers no low and no high) or the
  // first clear of the words.
  const pick = (spots: readonly PlacedWord[], set: readonly PlacedWord[], crossing?: PlacedWord) => {
    const clearOfCurve = spots.find((word) => clear(word, curve) && clear(word, near(set)));
    const crossed = [crossing, ...spots].find((word) => word && clear(word, near(set)));
    return clearOfCurve ?? (crossed && { ...crossed, overCurve: true });
  };
  const highSpots = [false, true].flatMap((end) => [over(high, end), under(high, end)].filter(inPlot));
  // Nothing is set before it, so a place is always found.
  const highWord = pick(highSpots, [], under(high, false))!;
  const lowSpots = [false, true].flatMap((end) => [under(low, end), over(low, end)].filter(inPlot));
  const lowWord = pick(lowSpots, [highWord], over(low, false)) ?? { ...over(low, false), overCurve: true };
  const topY = 1 + TAG_PAD.y + WORD_RISE;
  const topWord = pick([at(top, topY, false), at(top, topY, true)], [highWord, lowWord]);
  return [...(topWord ? [topWord] : []), highWord, lowWord];
}

const grown = (box: Box, by: number): Box => ({
  left: box.left - by,
  right: box.right + by,
  top: box.top - by,
  bottom: box.bottom + by,
});

// In hours: whole parts of a day, then whole days and weeks.
const STEPS = [1, 2, 3, 4, 6, 12, 24, 48, 3 * 24, 7 * 24, 14 * 24, 28 * 24];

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
