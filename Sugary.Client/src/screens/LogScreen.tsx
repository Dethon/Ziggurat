// The Log tab. Its parts are in `log/`: the record tiles and running session (RecordSection), the
// outcomes due (PendingSection), a day's entries (DaySection, drawn by `rows`) and a logged meal's
// sheet (MealSheet).
import { useCallback, useEffect, useRef, useState } from "react";
import { api } from "../api";
import { Icon } from "../components/Icon";
import { CakeStand } from "../components/Illustrations";
import { restoredReading } from "../blood";
import { askNow, changeNow, type Behind } from "../edit";
import { canStopNow, duration, restored as restoredSession, running, sessionMinutes, sessionName, startNow } from "../exercise";
import { errorMessage } from "../errors";
import { byDay, matches, pendingOutcomes, timeline, withDose, withoutDose } from "../log";
import { readAgain, readOlder, type Held, type Logged } from "../logged";
import { useMinute, useReturn } from "../clock";
import { openReads } from "../reads";
import { exerciseRecord, mealRecord, putDoseBack } from "../records";
import { useSettings } from "../settings";
import { useToast } from "../toast";
import { useTries } from "../trying";
import type { BloodReading, Dose, Exercise, GlucoseUnit, Meal, Outcome, Period } from "../types";
import { BloodSheet } from "./BloodSheet";
import { DoseSheet } from "./DoseSheet";
import { ExerciseSheet, type ExerciseOpening } from "./ExerciseSheet";
import { DaySection } from "./log/DaySection";
import { MealSheet } from "./log/MealSheet";
import { MealView } from "./log/MealView";
import { PendingSection } from "./log/PendingSection";
import { RecordSection, RunningCard, type Shortcut } from "./log/RecordSection";

const withoutId = <T extends { id: string }>(list: readonly T[], id: string): T[] => list.filter((one) => one.id !== id);

// `estimates` and `labels` say whether the server estimates a meal and reads a label yet, as on the
// meal screen. `readOnly` is somebody else's log.
export function LogScreen({
  estimates,
  labels,
  readOnly = false,
  onChanged,
}: {
  estimates: boolean;
  labels: boolean;
  readOnly?: boolean;
  onChanged: () => void;
}) {
  const { t } = useSettings();
  const toast = useToast();
  const [meals, setMeals] = useState<readonly Meal[] | null>(null);
  const loaded = useRef<Held["current"]>({ meals: [], more: false });
  const [doses, setDoses] = useState<readonly Dose[]>([]);
  const [sessions, setSessions] = useState<readonly Exercise[]>([]);
  const [readings, setReadings] = useState<readonly BloodReading[]>([]);
  // Her glucose unit, to say her blood readings in; null until read, and the sheet then reads it itself.
  const [unit, setUnit] = useState<GlucoseUnit | null>(null);
  const [bloodSheet, setBloodSheet] = useState<BloodReading | "new" | null>(null);
  const [exerciseSheet, setExerciseSheet] = useState<ExerciseOpening | null>(null);
  // Only to mark her period days.
  const [periods, setPeriods] = useState<Period[]>([]);
  const [doseSheet, setDoseSheet] = useState<Dose | "new" | null>(null);
  const [more, setMore] = useState(false);
  const { busy, error, tap, say, unread } = useTries();
  // The meal open in its sheet, drawn from the list so a dose changed from the sheet shows in it.
  const [openMeal, setOpenMeal] = useState<Meal | null>(null);
  const [query, setQuery] = useState("");
  const now = new Date(useMinute());

  const [reads] = useState(openReads);

  const read = useCallback(
    (part: (held: Held) => Promise<Logged>) =>
      reads.read(
        () => part(loaded),
        (log) => {
          loaded.current = log;
          setMeals(log.meals);
          setDoses(log.doses);
          setSessions(log.sessions);
          setReadings(log.readings);
          setMore(log.more);
          unread(null);
        },
        (failure) => unread(errorMessage(failure, t)),
      ),
    [t, unread, reads],
  );

  const load = useCallback(() => {
    void read(readAgain);
    api.periods().then(setPeriods, () => {});
    api.glucoseNow().then((now) => setUnit(now.unit), () => {});
  }, [read]);
  useEffect(load, [load]);
  useReturn(load);

  // A dose saved or deleted moves on or off the meal it is linked to, so the meal's insulin shows
  // without a reload.
  function relink(change: (meals: readonly Meal[]) => readonly Meal[]) {
    reads.changed();
    loaded.current = { ...loaded.current, meals: change(loaded.current.meals) };
    setMeals(loaded.current.meals);
  }

  const reread = () => void read(readAgain);

  // Shown as noted at once, and as it was again if that could not be saved.
  async function note(meal: Meal, outcome: Outcome, noted: (saved: Meal) => void = () => {}) {
    const show = (outcome: Outcome) => relink((current) => current.map((m) => (m.id === meal.id ? { ...m, outcome } : m)));
    show(outcome);
    say(
      await changeNow(mealRecord, meal, { outcome }, t, {
        saved: (saved) => {
          relink((current) => current.map((m) => (m.id === saved.id ? saved : m)));
          onChanged();
          noted(saved);
        },
        ...mealBehind,
        said: (failure) => {
          show(meal.outcome);
          return errorMessage(failure, t, "save");
        },
      }),
    );
  }

  const record = (meal: Meal, outcome: Outcome) =>
    note(meal, outcome, (saved) =>
      toast({
        text: t("outcomeNoted", { outcome: t(`outcome_${outcome}`) }),
        action: { label: t("undo"), run: () => void note(saved, meal.outcome) },
      }),
    );

  // What another phone did to something of this list, learnt as a save of it was refused.
  function mealElsewhere(now: Meal | null, was: Meal) {
    relink((current) => (now ? current.map((m) => (m.id === now.id ? now : m)) : withoutId(current, was.id)));
    onChanged();
  }
  const mealBehind: Behind<Meal> = { elsewhere: mealElsewhere, reread };
  const doseBehind: Behind<Dose> = { elsewhere: (now, was) => (now ? putDose(now) : dropDose(was.id)), reread };
  const sessionBehind: Behind<Exercise> = { elsewhere: (now, was) => (now ? putSession(now) : dropSession(was.id)), reread };
  const readingBehind: Behind<BloodReading> = { elsewhere: (now, was) => (now ? putReading(now) : dropReading(was.id)), reread };

  // What is on the list as it was last saved or deleted, so a failure said before it is no longer so.
  function listed() {
    reads.changed();
    say(null);
  }

  function putDose(dose: Dose) {
    listed();
    setDoses((current) => [dose, ...withoutId(current, dose.id)]);
    relink((current) => withDose(current, dose));
  }

  function dropDose(id: string) {
    listed();
    setDoses((current) => withoutId(current, id));
    relink((current) => withoutDose(current, id));
  }

  function putSession(session: Exercise) {
    listed();
    setSessions((current) => [session, ...withoutId(current, session.id)]);
  }

  function dropSession(id: string) {
    listed();
    setSessions((current) => withoutId(current, id));
  }

  function putReading(reading: BloodReading) {
    listed();
    setReadings((current) => [reading, ...withoutId(current, reading.id)]);
  }

  function dropReading(id: string) {
    listed();
    setReadings((current) => withoutId(current, id));
  }

  function doseSaved(dose: Dose) {
    setDoseSheet(null);
    putDose(dose);
    toast({ text: t("doseSaved") });
  }

  // A dose, session or reading deleted goes at once; the toast offers it back, saved again with every value she
  // recorded. One that could not be is offered again, under the same name: it may be only the answer that was lost.
  function offerBack<R>(text: string, putBack: (id: string) => Promise<R>, saved: (record: R) => void) {
    const id = crypto.randomUUID();
    const offer = () => toast({ text, action: { label: t("undo"), run: () => void undo() } });
    async function undo() {
      const why = await askNow(putBack(id), t, { saved, reread });
      say(why);
      if (why !== null) {
        offer();
      }
    }
    offer();
  }

  async function removeDose(dose: Dose) {
    try {
      await api.deleteDose(dose.id);
      setDoseSheet(null);
      dropDose(dose.id);
      offerBack(t("doseDeleted"), (id) => putDoseBack(dose, id), (kept) => {
        putDose(kept);
        // Back without a meal the list still shows.
        if (kept.mealIds.length < dose.mealIds.length) {
          reread();
        }
      });
    } catch (failure) {
      setDoseSheet(null);
      say(errorMessage(failure, t, "save"));
    }
  }

  async function startExercise(kind: Shortcut) {
    await tap(() =>
      askNow(api.createExercise(startNow(kind)), t, {
        saved: (started) => {
          putSession(started);
          toast({
            text: t("exerciseStarted", { kind: sessionName(started, t) }),
            action: {
              label: t("undo"),
              run: () =>
                void api.deleteExercise(started.id).then(
                  () => dropSession(started.id),
                  (failure) => say(errorMessage(failure, t, "save")),
                ),
            },
          });
        },
        reread,
      }),
    );
  }

  // One tap ends it now. A session left running past the longest one can be is not ended now: that
  // would save hours she did not do.
  async function stopExercise(session: Exercise) {
    if (!canStopNow(session)) {
      setExerciseSheet({ mode: "edit", session });
      return;
    }
    await tap(() =>
      changeNow(exerciseRecord, session, { endedAt: new Date().toISOString() }, t, {
        saved: (stopped) => {
          putSession(stopped);
          toast({
            text: t("exerciseStopped", {
              kind: sessionName(stopped, t),
              duration: duration(sessionMinutes(stopped) ?? 0, t),
            }),
          });
        },
        ...sessionBehind,
      }),
    );
  }

  async function removeExercise(session: Exercise) {
    try {
      await api.deleteExercise(session.id);
      setExerciseSheet(null);
      dropSession(session.id);
      offerBack(t("exerciseDeleted"), (id) => api.createExercise(restoredSession(session), id), putSession);
    } catch (failure) {
      setExerciseSheet(null);
      say(errorMessage(failure, t, "save"));
    }
  }

  function readingSaved(reading: BloodReading) {
    setBloodSheet(null);
    putReading(reading);
    toast({ text: t("bloodSaved") });
  }

  async function removeReading(reading: BloodReading) {
    try {
      await api.deleteBloodReading(reading.id);
      setBloodSheet(null);
      dropReading(reading.id);
      offerBack(t("bloodDeleted"), (id) => api.createBloodReading(restoredReading(reading), id), putReading);
    } catch (failure) {
      setBloodSheet(null);
      say(errorMessage(failure, t, "save"));
    }
  }

  const current = running(sessions);

  const searching = query.trim() !== "";
  const shown = (meals ?? []).filter((meal) => matches(meal, query));
  const pending = searching ? [] : pendingOutcomes(meals ?? [], now);
  // A search looks through meals by their foods; doses have none, so they step aside while it runs.
  const days = byDay(timeline(shown, searching ? [] : doses, searching ? [] : sessions, searching ? [] : readings));
  const empty = meals?.length === 0 && doses.length === 0 && sessions.length === 0 && readings.length === 0;
  // One deleted elsewhere is off the list, and still on the sheet, which says so.
  const open = openMeal && (meals?.find((meal) => meal.id === openMeal.id) ?? openMeal);

  return (
    <div className="screen">
      <h1 className="marked">
        <Icon name="book" size={28} />
        {t("tabLog")}
      </h1>
      {error && (
        <p className="notice notice-error" role="alert">
          <Icon name="alert" size={18} /> <span>{error}</span>
        </p>
      )}

      <div className="panes panes-log">
        <div className="pane pane-side">
          {/* The session going now, above all else, until she stops it. */}
          {meals !== null && current && !readOnly && (
            <RunningCard
              session={current}
              now={now}
              busy={busy}
              onStop={() => void stopExercise(current)}
              onOpen={() => setExerciseSheet({ mode: "edit", session: current })}
            />
          )}

          {meals !== null && !readOnly && (
            <RecordSection
              current={current}
              busy={busy}
              onDose={() => setDoseSheet("new")}
              onBlood={() => setBloodSheet("new")}
              onStart={(kind) => void startExercise(kind)}
              onExercise={setExerciseSheet}
            />
          )}

          {meals !== null && meals.length > 0 && (
            <label className="search">
              <Icon name="search" size={20} />
              <input
                type="search"
                value={query}
                placeholder={t("logSearch")}
                aria-label={t("logSearch")}
                onChange={(event) => setQuery(event.target.value)}
              />
            </label>
          )}

          {pending.length > 0 && !readOnly && (
            <PendingSection pending={pending} onOpen={setOpenMeal} onRecord={(meal, outcome) => void record(meal, outcome)} />
          )}
        </div>

        <div className="pane">
          {/* Under what she can add (beside it on a desktop), so an empty Log still opens on them. */}
          {empty && (
            <div className="empty">
              <CakeStand />
              <p className="empty-title">{t("logEmpty")}</p>
              <p className="small">{t("logEmptyHint")}</p>
            </div>
          )}

          {searching && shown.length === 0 && <p className="muted">{t("logSearchNone")}</p>}

          {days.map((day) => (
            <DaySection
              key={day.key}
              day={day}
              periods={periods}
              now={now}
              unit={unit}
              readOnly={readOnly}
              onMeal={setOpenMeal}
              onDose={setDoseSheet}
              onBlood={setBloodSheet}
              onExercise={(session) => setExerciseSheet({ mode: "edit", session })}
            />
          ))}

          {more && (
            <button type="button" className="button button-secondary" onClick={() => void read(readOlder)}>
              {t(searching ? "logSearchOlder" : "loadMore")}
            </button>
          )}
        </div>
      </div>

      {doseSheet && (
        <DoseSheet
          dose={doseSheet === "new" ? undefined : doseSheet}
          meals={meals ?? []}
          onClose={() => setDoseSheet(null)}
          onSaved={doseSaved}
          behind={doseBehind}
          onDelete={(dose) => void removeDose(dose)}
        />
      )}

      {bloodSheet && (
        <BloodSheet
          reading={bloodSheet === "new" ? undefined : bloodSheet}
          unit={unit ?? undefined}
          onClose={() => setBloodSheet(null)}
          onSaved={readingSaved}
          behind={readingBehind}
          onDelete={(reading) => void removeReading(reading)}
        />
      )}

      {exerciseSheet && (
        <ExerciseSheet
          opening={exerciseSheet}
          onClose={() => setExerciseSheet(null)}
          onSaved={(session, how) => {
            setExerciseSheet(null);
            putSession(session);
            toast({ text: how === "started" ? t("exerciseStarted", { kind: sessionName(session, t) }) : t("exerciseSaved") });
          }}
          behind={sessionBehind}
          onDelete={(session) => void removeExercise(session)}
        />
      )}

      {open && readOnly && <MealView meal={open} meals={meals ?? []} doses={doses} onClose={() => setOpenMeal(null)} />}
      {open && !readOnly && (
        <MealSheet
          meal={open}
          estimates={estimates}
          labels={labels}
          meals={meals ?? []}
          doses={doses}
          onDoseSaved={doseSaved}
          doseBehind={doseBehind}
          onDoseDelete={(dose) => void removeDose(dose)}
          onClose={() => setOpenMeal(null)}
          behind={mealBehind}
          onChanged={() => {
            setOpenMeal(null);
            say(null);
            onChanged();
            reread();
          }}
        />
      )}
    </div>
  );
}
