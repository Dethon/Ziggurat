import { useCallback, useEffect, useMemo, useState } from "react";
import { api } from "../api";
import { GlucoseChart } from "../components/GlucoseChart";
import { Icon } from "../components/Icon";
import { LoggedList } from "../components/LoggedList";
import { MINUTE, useMinute } from "../clock";
import { MAX_HOURS } from "../exercise";
import {
  formatGlucose,
  PERIODS,
  periodLabel,
  rememberedLook,
  rememberLook,
  SHOWS,
  UNIT_LABEL,
  windowOf,
  type GlucoseLook,
  type Period,
  type Shows,
} from "../glucose";
import { errorMessage } from "../errors";
import { timeline, type Entry } from "../log";
import { entriesIn, LONGEST_DRAWN, reaches } from "../overlay";
import { BloodSheet } from "./BloodSheet";
import { Current } from "./glucose/Current";
import { LinkCard } from "./glucose/LinkCard";
import { Statistics } from "./glucose/Statistics";
import { useSettings } from "../settings";
import { useToast } from "../toast";
import type { GlucoseCurve, GlucoseNow, GlucoseStatistics, GlucoseView } from "../types";

interface Read {
  period: Period;
  view: GlucoseView;
  curve: GlucoseCurve;
  statistics: GlucoseStatistics;
}

// Her glucose: where she is now, how her days went, what a clinic would read off them, and the
// LibreLinkUp account it all comes from. `readOnly` is somebody else's: her readings and figures, but
// never her account, which is hers to link, change or unlink.
export function GlucoseScreen({ readOnly = false }: { readOnly?: boolean }) {
  const { t, language } = useSettings();
  const minute = useMinute();
  const [state, setState] = useState<{ now: GlucoseNow; fetchedAt: number } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [look, setLook] = useState(rememberedLook);
  const { period, view, shows } = look;
  // Her curve and figures, and the period and view they are of.
  const [read, setRead] = useState<Read | null>(null);
  const { curve = null, statistics = null } = read ?? {};
  // Apart from the reading's own, which is read again meanwhile and would take it off the screen.
  const [unread, setUnread] = useState<string | null>(null);
  const [tries, setTries] = useState(0);
  // What she logged since `from`, and whether the last reading of it failed.
  const [log, setLog] = useState<{ from: string; entries: Entry[] } | null>(null);
  const [logUnreadable, setLogUnreadable] = useState(false);
  // Bumped by a blood reading saved here, so the log is read again with it.
  const [logSaves, setLogSaves] = useState(0);
  const [adding, setAdding] = useState(false);
  const toast = useToast();

  function changeLook(change: Partial<GlucoseLook>) {
    const next = { ...look, ...change };
    setLook(next);
    rememberLook(next);
  }

  const load = useCallback(async () => {
    try {
      const now = await api.glucoseNow();
      setState({ now, fetchedAt: Date.now() });
      setError(null);
    } catch (failure) {
      setError(errorMessage(failure, t));
    }
  }, [t]);

  // Read again every minute, as the poller does: the reading on screen is never older than that.
  useEffect(() => {
    void load();
  }, [load, minute]);

  const newest = state?.now.reading?.at ?? null;
  // The curve and the figures move only when a reading arrives, or she picks another period or view. What could not be
  // read is asked for again a minute later, and shown meanwhile as it last was, never as another period's.
  useEffect(() => {
    if (newest === null) {
      return;
    }
    const { from, to } = windowOf(period, Date.now());
    let current = true;
    let again: number | undefined;
    Promise.all([api.glucoseCurve(from, to, view), api.glucoseStatistics(period, view)]).then(
      ([curve, statistics]) => {
        if (current) {
          setRead({ period, view, curve, statistics });
          setUnread(null);
        }
      },
      (failure) => {
        if (current) {
          setRead((held) => (held?.period === period && held.view === view ? held : null));
          setUnread(errorMessage(failure, t));
          again = window.setTimeout(() => setTries((tries) => tries + 1), MINUTE);
        }
      },
    );
    return () => {
      current = false;
      window.clearTimeout(again);
    };
  }, [newest, period, view, t, tries]);

  // Read apart from the curve, which never waits on it nor fails with it.
  useEffect(() => {
    if (newest === null) {
      return;
    }
    const { from } = windowOf(period, Date.now());
    let current = true;
    readLog(from).then(
      (entries) => {
        if (current) {
          setLog({ from, entries });
          setLogUnreadable(false);
        }
      },
      () => current && setLogUnreadable(true),
    );
    return () => {
      current = false;
    };
  }, [newest, period, logSaves]);

  // The curve's own period of it, and only once it reaches back that far.
  const logged = useMemo(
    () =>
      curve && log && reaches(log.from, curve.from)
        ? entriesIn(log.entries, Date.parse(curve.from), Date.parse(curve.to))
        : null,
    [curve, log],
  );

  // Drawn over the curve whichever she picked, and at every period.
  const blood = useMemo(() => logged?.filter((entry) => entry.type === "blood") ?? [], [logged]);
  const tooLong = period > LONGEST_DRAWN;
  // With its lanes while its log is still being read, so the chart never jumps; without, once it could not.
  const withLog = shows === "log" && !tooLong && (logged !== null || !logUnreadable);
  const now = state?.now;
  return (
    <div className="screen">
      <h1 className="marked">
        <Icon name="curve" size={28} />
        {t("tabGlucose")}
      </h1>
      {(error ?? unread) && (
        <p className="notice notice-error" role="alert">
          <Icon name="alert" size={18} /> <span>{error ?? unread}</span>
        </p>
      )}

      {/* On a desktop her reading leads; under it one tray holds what the period chooses (her curve
          and her figures, side by side, the periods heading both), and her sensor, which no period
          touches, stands outside it. */}
      <div className="panes panes-glucose">
        <div className="pane pane-lead">
          {/* Where she sees a low the sensor says, she says what her blood said: on the reading's card,
              or alone with no card to hold it. */}
          {now && (now.reading || now.link) ? (
            <Current
              now={now}
              fetchedAt={state.fetchedAt}
              addBlood={readOnly ? undefined : <AddBlood onAdd={() => setAdding(true)} />}
            />
          ) : (
            now &&
            !readOnly && (
              <section className="card">
                <AddBlood onAdd={() => setAdding(true)} />
              </section>
            )
          )}

          {now?.reading && (
            <div className="glucose-period">
              <div className="glucose-period-head">
                <h2 id="period-title" className="glucose-period-title">
                  {t("glucosePeriodScope")}
                </h2>
                <div className="segmented" role="group" aria-labelledby="period-title">
                  {PERIODS.map((days) => (
                    <button
                      key={days}
                      type="button"
                      className={period === days ? "segment segment-on" : "segment"}
                      aria-pressed={period === days}
                      onClick={() => changeLook({ period: days })}
                    >
                      {periodLabel(days, t)}
                    </button>
                  ))}
                </div>
              </div>
              {/* Her curve, and under it what she logged while it was drawn. */}
              <div className="glucose-curve">
                <section className="card" aria-labelledby="curve-title">
                  <div className="glucose-curve-head">
                    <h2 id="curve-title" className="section-title">
                      {t("curveTitle")}
                    </h2>
                    <ShowsChoice shows={shows} onShows={(next) => changeLook({ shows: next })} />
                    <ViewSwitch view={view} onView={(next) => changeLook({ view: next })} />
                  </div>
                  {curve && curve.points.length > 0 ? (
                    <GlucoseChart
                      curve={curve}
                      unit={now.unit}
                      targetLow={now.targetLow}
                      targetHigh={now.targetHigh}
                      withLog={withLog}
                      logged={withLog ? logged : null}
                      blood={blood}
                      label={t(withLog && logged ? "curveSpokenLogged" : blood.length > 0 ? "curveSpokenBlood" : "curveSpoken", {
                        period: periodLabel(period, t),
                        low: formatGlucose(now.targetLow, now.unit, language),
                        high: formatGlucose(now.targetHigh, now.unit, language),
                        unit: UNIT_LABEL[now.unit],
                      })}
                    />
                  ) : (
                    curve && <p className="muted small">{t("curveEmpty")}</p>
                  )}
                  {shows === "log" && tooLong && <p className="muted small">{t("curveLogTooLong", { n: LONGEST_DRAWN })}</p>}
                </section>
                {curve && <LoggedList entries={logged} now={Date.parse(curve.to)} unit={now.unit} unreadable={logUnreadable} />}
              </div>
              {statistics && <Statistics figures={statistics} unit={now.unit} />}
            </div>
          )}
        </div>

        <div className="pane pane-side">
          {now && !readOnly && <LinkCard now={now} onChanged={() => void load()} />}
        </div>
      </div>

      {adding && now && (
        <BloodSheet
          unit={now.unit}
          onClose={() => setAdding(false)}
          onSaved={() => {
            setAdding(false);
            setLogSaves((saves) => saves + 1);
            toast({ text: t("bloodSaved") });
          }}
          behind={{ elsewhere: () => {}, reread: load }}
        />
      )}
    </div>
  );
}

// Everything she logged since `from`, and any session still going then: they are asked for by when
// they started.
async function readLog(from: string): Promise<Entry[]> {
  const sessionsFrom = new Date(Date.parse(from) - MAX_HOURS * 3_600_000).toISOString();
  const [meals, doses, sessions, readings] = await Promise.all([
    api.allMeals(from),
    api.allDoses(from),
    api.allExercise(sessionsFrom),
    api.allBloodReadings(from),
  ]);
  return timeline(meals, doses, sessions, readings);
}

// Her glucose alone, or with what she logged drawn over it.
function ShowsChoice({ shows, onShows }: { shows: Shows; onShows: (shows: Shows) => void }) {
  const { t } = useSettings();
  return (
    <div className="segmented glucose-shows" role="group" aria-label={t("curveShows")}>
      {SHOWS.map((option) => (
        <button
          key={option}
          type="button"
          className={shows === option ? "segment segment-on" : "segment"}
          aria-pressed={shows === option}
          onClick={() => onShows(option)}
        >
          {t(`curveShows_${option}`)}
        </button>
      ))}
    </div>
  );
}

// Whether the curve and the figures read smoothed values or the sensor's own.
function ViewSwitch({ view, onView }: { view: GlucoseView; onView: (view: GlucoseView) => void }) {
  const { t } = useSettings();
  return (
    <button
      type="button"
      role="switch"
      className="glucose-view"
      aria-checked={view === "smoothed"}
      title={t("curveSmoothedHint")}
      onClick={() => onView(view === "smoothed" ? "raw" : "smoothed")}
    >
      <span>{t("curveSmoothed")}</span>
      <span className="glucose-view-track" aria-hidden="true">
        <span className="glucose-view-thumb" />
      </span>
    </button>
  );
}

function AddBlood({ onAdd }: { onAdd: () => void }) {
  const { t } = useSettings();
  return (
    <button
      type="button"
      className="button button-quiet button-small add-blood"
      aria-label={t("glucoseAddBlood")}
      aria-haspopup="dialog"
      onClick={onAdd}
    >
      <Icon name="prick" size={18} />
      {t("glucoseAddBloodShort")}
    </button>
  );
}
