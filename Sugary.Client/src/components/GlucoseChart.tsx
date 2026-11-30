import { useMemo, useRef, useState, type PointerEvent } from "react";
import { chartBox, useWidth } from "../chart";
import { useWide } from "../wide";
import { chartTop, curvePath, curveRuns, formatGlucose, LOWEST, UNIT_LABEL } from "../glucose";
import { formatDate, formatShortDay, formatTime } from "../format";
import type { Entry } from "../log";
import { barWidth, marksOf, pointed, timeTicks } from "../overlay";
import { useSettings } from "../settings";
import type { GlucoseCurve, GlucoseUnit } from "../types";
import { LoggedLabels, LoggedMarks, markAmount, MarkKey, markKind, type MarkKind } from "./LoggedMarks";

// Drawn by hand, as every picture in the app is: one line, her target band behind it, the band's edges
// and the ends of the time named. A touch or a pointer along it reads the nearest point. Drawn for a
// phone's card, and drawn wider rather than larger on a desktop's (chartBox). Given what she logged in
// its period (`logged`), it draws that behind the curve (LoggedMarks), which keeps its own scale and
// height: the lanes are added around it.
const DRAWN = { width: 320, height: 180 };
const WIDE_TALLEST = 2.2;
const PLOT = { left: 34, right: 8, top: 8, bottom: 22 };
const LANES = { top: 22, bottom: 16 };
const BASAL_LANE = -14;
const NO_LANES = { top: 0, bottom: 0 };
// How near what she logged a touch must be to read it, in the chart's own units.
const REACH = 12;
// Past this the readout, with all it may say, fits one line.
const ONE_LINE = 430;
// A day's name centred this near the chart's end would be cut off.
const TICK_EDGE = 14;

export function GlucoseChart({
  curve,
  unit,
  targetLow,
  targetHigh,
  logged = null,
  label,
}: {
  curve: GlucoseCurve;
  unit: GlucoseUnit;
  targetLow: number;
  targetHigh: number;
  logged?: readonly Entry[] | null;
  label: string;
}) {
  const { t, language } = useSettings();
  const [hovered, setHovered] = useState<{ index: number; at: number } | null>(null);
  const card = useRef<HTMLDivElement>(null);
  // A wide window gives the curve the room the glucose screen has under it, so its swings read.
  const box = chartBox(useWidth(card), DRAWN, useWide() ? WIDE_TALLEST : undefined);
  const lanes = logged ? LANES : NO_LANES;
  const { width } = box;
  const height = box.height + lanes.top + lanes.bottom;
  const plotWidth = width - PLOT.left - PLOT.right;
  const plotHeight = box.height - PLOT.top - PLOT.bottom;
  const from = Date.parse(curve.from);
  const to = Date.parse(curve.to);
  const frame = useMemo(
    () => ({ from, to, width: plotWidth, height: plotHeight, low: LOWEST, high: chartTop(curve.points) }),
    [from, to, plotWidth, plotHeight, curve],
  );
  const runs = useMemo(() => curveRuns(curve.points, curve.bucketMinutes, frame), [curve, frame]);
  const y = (mgPerDl: number) => ((frame.high - mgPerDl) / (frame.high - frame.low)) * plotHeight;
  const x = (at: number) => ((at - from) / (to - from)) * plotWidth;
  const days = (to - from) / 86_400_000;
  const tick = (at: number) =>
    days <= 2 ? formatTime(new Date(at).toISOString(), language) : formatDate(new Date(at), language);
  // A wide chart names more of its times, about as far apart as a phone's three. Over what she logged
  // they are whole hours or midnights, each with a line up the chart, to place it in her day.
  const parts = width > 480 ? 6 : 4;
  const ticks = logged
    ? timeTicks(from, to, parts + 1)
    : Array.from({ length: parts - 1 }, (_, part) => from + ((to - from) * (part + 1)) / parts);
  const marks = useMemo(() => logged && marksOf(logged, { from, to, width: plotWidth }), [logged, from, to, plotWidth]);
  const plot = useMemo(
    () => ({ width: plotWidth, height: plotHeight, basalLane: BASAL_LANE, exerciseLane: plotHeight + LANES.bottom / 2 }),
    [plotWidth, plotHeight],
  );
  const bar = barWidth(plotWidth, days);

  function point(event: PointerEvent<SVGSVGElement>) {
    const box = event.currentTarget.getBoundingClientRect();
    const at = from + (((event.clientX - box.left) / box.width) * width - PLOT.left) / plotWidth * (to - from);
    const nearest = curve.points.reduce(
      (best, p, index) => (Math.abs(Date.parse(p.at) - at) < Math.abs(Date.parse(curve.points[best].at) - at) ? index : best),
      0,
    );
    setHovered({ index: nearest, at });
  }

  // A curve read again while she points may be shorter than the one she pointed at.
  const shown = hovered === null ? null : (curve.points[hovered.index] ?? null);
  const beside = logged && hovered ? pointed(logged, hovered.at, (REACH / plotWidth) * (to - from), to) : [];
  return (
    <div ref={card} className="glucose-chart">
      {marks && (
        <Key
          kinds={[
            "glucose",
            "range",
            ...(marks.carbs.length > 0 ? (["carbs"] as const) : []),
            ...(marks.rapid.length > 0 ? (["rapid"] as const) : []),
            ...(marks.basal.length > 0 ? (["basal"] as const) : []),
            ...(marks.exercise.length > 0 ? (["exercise"] as const) : []),
          ]}
          range={{ low: formatGlucose(targetLow, unit, language), high: formatGlucose(targetHigh, unit, language) }}
        />
      )}
      <p
        className={`glucose-readout${logged ? " glucose-readout-logged" : ""}${width > ONE_LINE ? " glucose-readout-wide" : ""}`}
        aria-hidden="true"
      >
        {shown && (
          <span>
            <strong>{formatGlucose(shown.mgPerDl, unit, language)}</strong> {UNIT_LABEL[unit]} ·{" "}
            {days <= 2 ? formatTime(shown.at, language) : `${formatShortDay(shown.at, language)} ${formatTime(shown.at, language)}`}
          </span>
        )}
        {logged && !shown && t("curvePointHint")}
        {beside.map((entry) => (
          <span key={entry.id} className="glucose-readout-mark">
            <MarkKey kind={markKind(entry)} />
            <strong>{markAmount(entry, to, t, language)}</strong> {formatTime(new Date(entry.at).toISOString(), language)}
          </span>
        ))}
      </p>
      <svg
        viewBox={`0 0 ${width} ${height}`}
        role="img"
        aria-label={label}
        onPointerMove={point}
        onPointerDown={point}
        onPointerLeave={() => setHovered(null)}
      >
        <g transform={`translate(${PLOT.left} ${PLOT.top + lanes.top})`}>
          <rect
            className="glucose-chart-band"
            x={0}
            y={y(targetHigh)}
            width={plotWidth}
            height={y(targetLow) - y(targetHigh)}
          />
          {marks && (
            <>
              {ticks.map((at) => (
                <line key={at} className="glucose-chart-time" x1={x(at)} x2={x(at)} y1={0} y2={plotHeight} />
              ))}
              {marks.basal.length > 0 && (
                <>
                  <line className="glucose-chart-axis" x1={0} x2={plotWidth} y1={plot.basalLane} y2={plot.basalLane} />
                  <text className="glucose-chart-label" x={-6} y={plot.basalLane} dy="0.35em" textAnchor="end">
                    {t("curveLaneBasal")}
                  </text>
                </>
              )}
              {marks.exercise.length > 0 && (
                <text className="glucose-chart-label" x={-6} y={plot.exerciseLane} dy="0.35em" textAnchor="end">
                  {t("curveLaneExercise")}
                </text>
              )}
              <LoggedMarks
                marks={marks}
                bar={bar}
                plot={plot}
                pointed={new Set(beside.map((entry) => entry.id))}
              />
              <LoggedLabels marks={marks} bar={bar} plot={plot} runs={runs} t={t} language={language} />
            </>
          )}
          {[targetLow, targetHigh].map((edge) => (
            <g key={edge}>
              <line className="glucose-chart-edge" x1={0} x2={plotWidth} y1={y(edge)} y2={y(edge)} />
              <text className="glucose-chart-label" x={-6} y={y(edge)} dy="0.35em" textAnchor="end">
                {formatGlucose(edge, unit, language)}
              </text>
            </g>
          ))}
          <text className="glucose-chart-label" x={-6} y={0} dy="0.7em" textAnchor="end">
            {formatGlucose(frame.high, unit, language)}
          </text>
          <line className="glucose-chart-axis" x1={0} x2={plotWidth} y1={plotHeight} y2={plotHeight} />
          {ticks
            .filter((at) => x(at) <= plotWidth - TICK_EDGE)
            .map((at) => (
              <text key={at} className="glucose-chart-label" x={x(at)} y={plotHeight + lanes.bottom + 16} textAnchor="middle">
                {tick(at)}
              </text>
            ))}
          {runs.map((run, index) => (
            <path key={index} className="glucose-chart-line" d={curvePath(run)} />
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
