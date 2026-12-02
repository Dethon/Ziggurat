import { memo, useId } from "react";
import { formatGrams, shownTotal } from "../carbs";
import { canStopNow, duration, elapsedMinutes, sessionMinutes } from "../exercise";
import { formatUnits } from "../format";
import { formatGlucose, UNIT_LABEL, type XY } from "../glucose";
import type { Language, Translate } from "../i18n";
import type { Entry } from "../log";
import { LETTER, placeLabels, runBoxes, type Bar, type Box, type Marks } from "../overlay";
import type { GlucoseUnit } from "../types";

// What the curve's key, its readout and the list under it name by one drawing each.
export type MarkKind = "glucose" | "range" | "carbs" | "rapid" | "basal" | "exercise" | "blood";

export function markKind(entry: Entry): MarkKind {
  switch (entry.type) {
    case "meal":
      return "carbs";
    case "dose":
      return entry.dose.kind;
    case "exercise":
      return "exercise";
    case "blood":
      return "blood";
  }
}

// How much of it there was, as the Log says it: grams, units, how long (so far, while it runs) or the
// glucose in her blood, in her unit.
export function markAmount(entry: Entry, now: number, t: Translate, language: Language, unit: GlucoseUnit): string {
  switch (entry.type) {
    case "meal":
      return t("grams", { n: formatGrams(shownTotal(entry.meal.items).best) });
    case "dose":
      return t("unitsCount", { n: formatUnits(entry.dose.units, language) });
    case "exercise": {
      const minutes = sessionMinutes(entry.session);
      return minutes === null && !canStopNow(entry.session, new Date(now))
        ? t("exerciseTooLong")
        : duration(minutes ?? elapsedMinutes(entry.session, new Date(now)), t);
    }
    case "blood":
      return `${formatGlucose(entry.reading.mgPerDl, unit, language)} ${UNIT_LABEL[unit]}`;
  }
}

// A pearl's radius on the chart: a reading of its own, a little smaller than the one pointed at.
export const PEARL_R = 4;

// A blood reading as the chart draws it: a red pearl, lit from the top left so it reads as a bead over
// the line rather than a hole in it.
export function Pearl({ x, y, r }: XY & { r: number }) {
  return (
    <g className="pearl">
      <circle cx={x} cy={y} r={r} />
      <circle className="pearl-light" cx={x - r * 0.35} cy={y - r * 0.35} r={r * 0.32} />
    </g>
  );
}

// A mark as the chart draws it, small, beside its name.
export function MarkKey({ kind }: { kind: MarkKind }) {
  return (
    <svg className={`mark-key mark-key-${kind}`} viewBox="0 0 14 14" width={14} height={14} aria-hidden="true">
      {kind === "glucose" && <path d="M1 7h12" />}
      {kind === "range" && <rect x={1} y={1} width={12} height={12} rx={3} />}
      {kind === "carbs" && (
        <>
          <rect x={3} y={3} width={8} height={10} />
          <path d="M3 3h8" />
        </>
      )}
      {kind === "rapid" && <rect x={5} y={1} width={4} height={12} rx={1} />}
      {kind === "basal" && <path d="M7 2l5 5-5 5-5-5Z" />}
      {kind === "exercise" && <path d="M1.5 5.5l4-4M1.5 12.5l11-11M8.5 12.5l4-4M1.5 1.5h11v11h-11Z" />}
      {kind === "blood" && <Pearl x={7} y={7} r={5} />}
    </svg>
  );
}

// A carb bar rises at most this share of the plot and a rapid one hangs at most this share, so on their
// own two sides they never meet, and the curve between them stays the first thing read.
const CARBS_SHARE = 0.42;
const RAPID_SHARE = 0.3;
// Small enough that a real amount is never drawn as nothing.
const SHORTEST = 4;
// A session too short for the period's scale is drawn in its lane alone, at least this wide: a hatched
// band a pixel across would read as a line.
const NARROWEST_BAND = 4;
const NARROWEST_SESSION = 5;
// How far a basal dose's diamond reaches each way from its middle.
export const DIAMOND = 4.5;
const LABEL_EDGE = 8;

const barHeight = (bar: Bar, share: number, plotHeight: number) => Math.max(SHORTEST, bar.size * share * plotHeight);

// Rapid insulin is drawn narrower than carbs, so the two never read as one bar.
const rapidWidth = (bar: number) => Math.max(1.5, bar / 2);

export interface Plot {
  width: number;
  height: number;
  // Where each lane's middle is: basal's over the plot, exercise's under its floor.
  basalLane: number;
  exerciseLane: number;
}

// What she logged, drawn behind her curve so no bar ever hides a reading, a low above all. Carbs rise
// from the floor and rapid insulin hangs from the top; basal and exercise have a lane each. No axis
// measures them: a bar is compared with its own kind, and says its amount itself or when pointed at.
export function LoggedMarks({
  marks,
  bar,
  plot,
  pointed,
}: {
  marks: Marks;
  bar: number;
  plot: Plot;
  pointed: ReadonlySet<string>;
}) {
  const hatch = useId();
  const on = (id: string) => (pointed.has(id) ? " logged-pointed" : "");
  const rapidBar = rapidWidth(bar);
  return (
    <g className="logged">
      <defs>
        <pattern id={hatch} width={5} height={5} patternUnits="userSpaceOnUse" patternTransform="rotate(45)">
          <line className="logged-hatch" x1={0} x2={0} y1={0} y2={5} />
        </pattern>
      </defs>
      {marks.exercise.map(({ id, x, width }) => (
        <g key={id} className={`logged-exercise${on(id)}`}>
          {width >= NARROWEST_BAND && (
            <rect className="logged-band" x={x} y={0} width={width} height={plot.height} fill={`url(#${hatch})`} />
          )}
          <rect
            className="logged-session"
            x={Math.min(x, plot.width - NARROWEST_SESSION)}
            y={plot.exerciseLane - 2.5}
            width={Math.max(NARROWEST_SESSION, width)}
            height={5}
            rx={2}
          />
        </g>
      ))}
      {marks.carbs.map((meal) => {
        const height = barHeight(meal, CARBS_SHARE, plot.height);
        return (
          <g key={meal.id} className={`logged-carbs${on(meal.id)}`}>
            <rect x={meal.x - bar / 2} y={plot.height - height} width={bar} height={height} />
            <line x1={meal.x - bar / 2} x2={meal.x + bar / 2} y1={plot.height - height} y2={plot.height - height} />
          </g>
        );
      })}
      {marks.rapid.map((dose) => (
        <rect
          key={dose.id}
          className={`logged-rapid${on(dose.id)}`}
          x={dose.x - rapidBar / 2}
          y={0}
          width={rapidBar}
          height={barHeight(dose, RAPID_SHARE, plot.height)}
          rx={Math.min(1, rapidBar / 2)}
        />
      ))}
      {marks.basal.map(({ id, x }) => (
        <path
          key={id}
          className={`logged-basal${on(id)}`}
          d={`M${x} ${plot.basalLane - DIAMOND}l${DIAMOND} ${DIAMOND}-${DIAMOND} ${DIAMOND}-${DIAMOND}-${DIAMOND}Z`}
        />
      ))}
    </g>
  );
}

const barBox = (bar: Bar, width: number, top: number, bottom: number): Box => ({
  left: bar.x - width / 2,
  right: bar.x + width / 2,
  top,
  bottom,
});

// The amounts by their bars: at its end, else beside it, and only clear of the curve and of every bar.
// Placing them reads the whole curve, so they are placed again only when something moved.
export const LoggedLabels = memo(function LoggedLabels({
  marks,
  bar,
  plot,
  runs,
  pearls,
  words,
  t,
  language,
}: {
  marks: Marks;
  bar: number;
  plot: Plot;
  runs: readonly (readonly XY[])[];
  pearls: readonly XY[];
  // The chart's own words inside the plot, kept clear as the bars are.
  words: readonly Box[];
  t: Translate;
  language: Language;
}) {
  const rapidBar = rapidWidth(bar);
  const label = (kind: string, mark: Bar, text: string, width: number, end: number, past: 1 | -1) => {
    const beside = width / 2 + (text.length * LETTER) / 2 + 3;
    // Beside a bar as short as its own label, it still stands clear of the floor and of the top.
    const level = Math.min(plot.height - LABEL_EDGE, Math.max(LABEL_EDGE, end - past * 6));
    return {
      id: mark.id,
      kind,
      text,
      width: text.length * LETTER,
      value: mark.value,
      spots: [
        { x: mark.x, y: end + past * 9 },
        { x: mark.x + beside, y: level },
        { x: mark.x - beside, y: level },
      ],
    };
  };
  const carbs = marks.carbs.map((meal) => ({ meal, top: plot.height - barHeight(meal, CARBS_SHARE, plot.height) }));
  const rapid = marks.rapid.map((dose) => ({ dose, bottom: barHeight(dose, RAPID_SHARE, plot.height) }));
  const labels = [
    ...carbs.map(({ meal, top }) => label("carbs", meal, t("grams", { n: formatGrams(meal.value) }), bar, top, -1)),
    ...rapid.map(({ dose, bottom }) =>
      label("rapid", dose, t("unitsCount", { n: formatUnits(dose.value, language) }), rapidBar, bottom, 1),
    ),
  ];
  const texts = new Map(labels.map(({ id, text }) => [id, text]));
  const taken = [
    ...runBoxes(runs),
    ...pearls.map(({ x, y }) => ({ left: x - PEARL_R, right: x + PEARL_R, top: y - PEARL_R, bottom: y + PEARL_R })),
    ...carbs.map(({ meal, top }) => barBox(meal, bar, top, plot.height)),
    ...rapid.map(({ dose, bottom }) => barBox(dose, rapidBar, 0, bottom)),
    ...words,
  ];
  return (
    <g className="logged-labels">
      {placeLabels(labels, taken, plot.width).map(({ id, x, y }) => (
        <text key={id} className="glucose-chart-label" x={x} y={y} dy="0.35em" textAnchor="middle">
          {texts.get(id)}
        </text>
      ))}
    </g>
  );
});
