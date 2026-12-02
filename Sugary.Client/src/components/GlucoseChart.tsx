import { useLayoutEffect, useMemo, useRef, useState, type PointerEvent } from "react";
import { chartBox, useWidth } from "../chart";
import { useDesktop, useWide } from "../wide";
import { chartTop, curvePath, curveRuns, formatGlucose, LOWEST, UNIT_LABEL } from "../glucose";
import { formatDate, formatShortDay, formatTime } from "../format";
import type { Entry } from "../log";
import {
  barWidth,
  baselineOn,
  baselineOver,
  LETTER,
  marksOf,
  pearlsOf,
  pointed,
  runBoxes,
  scaleWords,
  tagBox,
  timeTicks,
  WORD_X,
  type PlacedWord,
} from "../overlay";
import { useSettings } from "../settings";
import type { GlucoseCurve, GlucoseUnit } from "../types";
import { DIAMOND, LoggedLabels, LoggedMarks, markAmount, MarkKey, markKind, Pearl, PEARL_R, type MarkKind } from "./LoggedMarks";

// Drawn by hand, as every picture in the app is: one line, her target band behind it, the band's edges
// and the ends of the time named. A touch or a pointer along it reads the nearest point. Drawn for a
// phone's card, and drawn wider rather than larger on a desktop's (chartBox). Given what she logged in
// its period (`withLog`), it draws that behind the curve (LoggedMarks), which keeps its own scale and
// height: the lanes are added around it. Her blood readings (`blood`) are drawn whichever she picked, as
// red pearls over the line, since they are glucose on the curve's own scale; with none, the curve alone
// is drawn as it always was. A phone's card has no room for a gutter of words beside it: there its scale
// and lanes are named inside the plot (`inside`), under the line, and a scale word with no place clear of
// it is drawn over it, inside her band, so it covers no low and no high (scaleWords). Each is on a tag in
// a colour the plot never uses, so it reads as a name, never as something she logged.
const DRAWN = { width: 320, height: 180 };
const WIDE_TALLEST = 2.2;
const PLOT = { left: 34, right: 8, top: 8, bottom: 22 };
const PLOT_INSIDE = { ...PLOT, left: 8 };
const LANES = { top: 22, bottom: 16 };
// Inside the plot basal's name sits over its lane's line, clear of the diamonds on it, so the lane has
// the room for its tag over the line.
const LANES_INSIDE = { ...LANES, top: 28 };
const BASAL_LANE = -14;
const NO_LANES = { top: 0, bottom: 0 };
// How near what she logged a touch must be to read it, in the chart's own units.
const REACH = 12;
// Past this the readout, with all it may say, fits one line.
const ONE_LINE = 430;
const LOGGED_KINDS = ["carbs", "rapid", "basal", "exercise"] as const;
// A day's name centred this near either end of the chart would be cut off.
const TICK_EDGE = 14;

export function GlucoseChart({
  curve,
  unit,
  targetLow,
  targetHigh,
  withLog,
  logged,
  blood,
  label,
}: {
  curve: GlucoseCurve;
  unit: GlucoseUnit;
  targetLow: number;
  targetHigh: number;
  // Drawn with the room for what she logged, and with it once it is read.
  withLog: boolean;
  logged: readonly Entry[] | null;
  // Her blood readings in the period, drawn with the log or without it.
  blood: readonly Entry[];
  label: string;
}) {
  const { t, language } = useSettings();
  const [hovered, setHovered] = useState<{ index: number; at: number } | null>(null);
  // The svg, not its card: on a phone it runs through the card's padding (styles.css).
  const drawing = useRef<SVGSVGElement>(null);
  // A wide window gives the curve the room the glucose screen has under it, so its swings read.
  const box = chartBox(useWidth(drawing), DRAWN, useWide() ? WIDE_TALLEST : undefined);
  const inside = !useDesktop();
  const edges = inside ? PLOT_INSIDE : PLOT;
  const lanes = withLog ? (inside ? LANES_INSIDE : LANES) : NO_LANES;
  const { width } = box;
  const height = box.height + lanes.top + lanes.bottom;
  const plotWidth = width - edges.left - edges.right;
  const plotHeight = box.height - edges.top - edges.bottom;
  const from = Date.parse(curve.from);
  const to = Date.parse(curve.to);
  const frame = useMemo(
    () => ({
      from,
      to,
      width: plotWidth,
      height: plotHeight,
      low: LOWEST,
      high: chartTop(
        curve.points,
        blood.flatMap((entry) => (entry.type === "blood" ? [entry.reading.mgPerDl] : [])),
      ),
    }),
    [from, to, plotWidth, plotHeight, curve, blood],
  );
  const pearls = useMemo(() => pearlsOf(blood, frame), [blood, frame]);
  // What a touch reads beside the curve: everything she logged, or her blood readings alone.
  const pointable = logged ?? blood;
  const readsMarks = withLog || pearls.length > 0;
  const runs = useMemo(() => curveRuns(curve.points, curve.bucketMinutes, frame), [curve, frame]);
  const y = (mgPerDl: number) => ((frame.high - mgPerDl) / (frame.high - frame.low)) * plotHeight;
  const x = (at: number) => ((at - from) / (to - from)) * plotWidth;
  const days = (to - from) / 86_400_000;
  const tick = (at: number) =>
    days <= 2 ? formatTime(new Date(at).toISOString(), language) : formatDate(new Date(at), language);
  // A wide chart names more of its times, about as far apart as a phone's three. Over what she logged
  // they are whole hours or midnights, each with a line up the chart, to place it in her day.
  const parts = width > 480 ? 6 : 4;
  const ticks = withLog
    ? timeTicks(from, to, parts + 1)
    : Array.from({ length: parts - 1 }, (_, part) => from + ((to - from) * (part + 1)) / parts);
  const marks = useMemo(() => logged && marksOf(logged, { from, to, width: plotWidth }), [logged, from, to, plotWidth]);
  const plot = useMemo(
    () => ({ width: plotWidth, height: plotHeight, basalLane: BASAL_LANE, exerciseLane: plotHeight + LANES.bottom / 2 }),
    [plotWidth, plotHeight],
  );
  const bar = barWidth(plotWidth, days);
  // On a phone the scale's words are inside the plot, clear of the curve where they can be (scaleWords),
  // and the amounts keep clear of them as of the bars.
  const words = useMemo(() => {
    if (!inside) {
      return [];
    }
    const at = (mgPerDl: number) => ((frame.high - mgPerDl) / (frame.high - frame.low)) * plotHeight;
    const named = (mgPerDl: number) => ({ text: formatGlucose(mgPerDl, unit, language), y: at(mgPerDl) });
    const top = formatGlucose(frame.high, unit, language);
    return scaleWords(top, named(targetHigh), named(targetLow), { width: plotWidth, floor: plotHeight }, runBoxes(runs));
  }, [inside, frame, plotWidth, plotHeight, targetHigh, targetLow, unit, language, runs]);
  const wordBoxes = useMemo(() => words.map(({ box }) => box), [words]);

  function point(event: PointerEvent<SVGSVGElement>) {
    const box = event.currentTarget.getBoundingClientRect();
    const at = from + (((event.clientX - box.left) / box.width) * width - edges.left) / plotWidth * (to - from);
    const nearest = curve.points.reduce(
      (best, p, index) => (Math.abs(Date.parse(p.at) - at) < Math.abs(Date.parse(curve.points[best].at) - at) ? index : best),
      0,
    );
    setHovered({ index: nearest, at });
  }

  // A curve read again while she points may be shorter than the one she pointed at.
  const shown = hovered === null ? null : (curve.points[hovered.index] ?? null);
  const beside = hovered ? pointed(pointable, hovered.at, (REACH / plotWidth) * (to - from), to) : [];
  return (
    <div className="glucose-chart">
      {readsMarks && (
        <Key
          kinds={[
            "glucose",
            ...(withLog ? (["range", ...LOGGED_KINDS.filter((kind) => marks === null || marks[kind].length > 0)] as const) : []),
            ...(pearls.length > 0 ? (["blood"] as const) : []),
          ]}
          range={{ low: formatGlucose(targetLow, unit, language), high: formatGlucose(targetHigh, unit, language) }}
        />
      )}
      <p
        className={`glucose-readout${readsMarks ? " glucose-readout-logged" : ""}${width > ONE_LINE ? " glucose-readout-wide" : ""}`}
        aria-hidden="true"
      >
        {shown && (
          <span>
            <strong>{formatGlucose(shown.mgPerDl, unit, language)}</strong> {UNIT_LABEL[unit]} ·{" "}
            {days <= 2 ? formatTime(shown.at, language) : `${formatShortDay(shown.at, language)} ${formatTime(shown.at, language)}`}
          </span>
        )}
        {readsMarks && !shown && t("curvePointHint")}
        {beside.map((entry) => (
          <span key={entry.id} className="glucose-readout-mark">
            <MarkKey kind={markKind(entry)} />
            <strong>{markAmount(entry, to, t, language, unit)}</strong> {formatTime(new Date(entry.at).toISOString(), language)}
          </span>
        ))}
      </p>
      <svg
        ref={drawing}
        viewBox={`0 0 ${width} ${height}`}
        role="img"
        aria-label={label}
        onPointerMove={point}
        onPointerDown={point}
        onPointerLeave={() => setHovered(null)}
      >
        <g transform={`translate(${edges.left} ${edges.top + lanes.top})`}>
          <rect
            className="glucose-chart-band"
            x={0}
            y={y(targetHigh)}
            width={plotWidth}
            height={y(targetLow) - y(targetHigh)}
          />
          {withLog &&
            ticks.map((at) => <line key={at} className="glucose-chart-time" x1={x(at)} x2={x(at)} y1={0} y2={plotHeight} />)}
          {marks && (
            <>
              {marks.basal.length > 0 && (
                <>
                  <line className="glucose-chart-axis" x1={0} x2={plotWidth} y1={plot.basalLane} y2={plot.basalLane} />
                  {inside ? (
                    <WordTag text={t("curveLaneBasal")} x={WORD_X} y={baselineOver(plot.basalLane - DIAMOND)} end={false} />
                  ) : (
                    <text className="glucose-chart-label" x={-6} y={plot.basalLane} dy="0.35em" textAnchor="end">
                      {t("curveLaneBasal")}
                    </text>
                  )}
                </>
              )}
              {marks.exercise.length > 0 &&
                (inside ? (
                  <WordTag text={t("curveLaneExercise")} x={WORD_X} y={baselineOn(plot.exerciseLane)} end={false} />
                ) : (
                  <text className="glucose-chart-label" x={-6} y={plot.exerciseLane} dy="0.35em" textAnchor="end">
                    {t("curveLaneExercise")}
                  </text>
                ))}
              <LoggedMarks
                marks={marks}
                bar={bar}
                plot={plot}
                pointed={new Set(beside.map((entry) => entry.id))}
              />
              <LoggedLabels
                marks={marks}
                bar={bar}
                plot={plot}
                runs={runs}
                pearls={pearls}
                words={wordBoxes}
                t={t}
                language={language}
              />
            </>
          )}
          {[targetLow, targetHigh].map((edge) => (
            <g key={edge}>
              <line className="glucose-chart-edge" x1={0} x2={plotWidth} y1={y(edge)} y2={y(edge)} />
              {!inside && (
                <text className="glucose-chart-label" x={-6} y={y(edge)} dy="0.35em" textAnchor="end">
                  {formatGlucose(edge, unit, language)}
                </text>
              )}
            </g>
          ))}
          {inside ? (
            <ScaleWords words={words.filter(({ overCurve }) => !overCurve)} />
          ) : (
            <text className="glucose-chart-label" x={-6} y={0} dy="0.7em" textAnchor="end">
              {formatGlucose(frame.high, unit, language)}
            </text>
          )}
          <line className="glucose-chart-axis" x1={0} x2={plotWidth} y1={plotHeight} y2={plotHeight} />
          {ticks
            .filter((at) => x(at) >= TICK_EDGE - edges.left && x(at) <= plotWidth - TICK_EDGE)
            .map((at) => (
              <text key={at} className="glucose-chart-label" x={x(at)} y={plotHeight + lanes.bottom + 16} textAnchor="middle">
                {tick(at)}
              </text>
            ))}
          {runs.map((run, index) => (
            <path key={index} className="glucose-chart-line" d={curvePath(run)} />
          ))}
          <ScaleWords words={words.filter(({ overCurve }) => overCurve)} />
          {pearls.map(({ id, x: px, y: py }) => (
            <g key={id} className={beside.some((entry) => entry.id === id) ? "pearl-pointed" : undefined}>
              <Pearl x={px} y={py} r={PEARL_R} />
            </g>
          ))}
          {shown && (
            <g className="glucose-chart-hover">
              <line x1={x(Date.parse(shown.at))} x2={x(Date.parse(shown.at))} y1={0} y2={plotHeight} />
              <circle cx={x(Date.parse(shown.at))} cy={y(Math.min(frame.high, Math.max(frame.low, shown.mgPerDl)))} r={4.5} />
            </g>
          )}
        </g>
      </svg>
    </div>
  );
}

// The scale's words set inside the plot (scaleWords), each on its tag.
function ScaleWords({ words }: { words: readonly PlacedWord[] }) {
  return words.map(({ text, x, y, end }) => <WordTag key={`${text} ${y}`} text={text} x={x} y={y} end={end} />);
}

// A word inside the plot on its tag, sized to its letters as drawn once they are; placing it counted on
// a letter's usual width (LETTER), which the tag never outgrows by much.
function WordTag({ text, x, y, end }: { text: string; x: number; y: number; end: boolean }) {
  const letters = useRef<SVGTextElement>(null);
  const [wide, setWide] = useState(text.length * LETTER);
  useLayoutEffect(() => {
    const drawn = letters.current?.getComputedTextLength();
    if (drawn) {
      setWide(drawn);
    }
  }, [text]);
  const tag = tagBox({ x, y, end }, wide);
  return (
    <g className="glucose-chart-tag">
      <rect x={tag.left} y={tag.top} width={tag.right - tag.left} height={tag.bottom - tag.top} rx={3} />
      <text ref={letters} x={x} y={y} textAnchor={end ? "end" : "start"}>
        {text}
      </text>
    </g>
  );
}

// What each mark is, for those the period has.
function Key({ kinds, range }: { kinds: readonly MarkKind[]; range: { low: string; high: string } }) {
  const { t } = useSettings();
  return (
    <ul className="glucose-key">
      {kinds.map((kind) => (
        <li key={kind}>
          <MarkKey kind={kind} />
          {kind === "glucose" ? t("tabGlucose") : t(`curveKey_${kind}`, kind === "range" ? range : undefined)}
        </li>
      ))}
    </ul>
  );
}
