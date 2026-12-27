import { Icon } from "../../components/Icon";
import { canStopNow, duration, elapsedMinutes, EXERCISE_ICON, sessionName } from "../../exercise";
import { formatTime } from "../../format";
import { useSettings } from "../../settings";
import type { Exercise } from "../../types";
import type { ExerciseOpening } from "../ExerciseSheet";

// The two she does most, a tap each.
export const SHORTCUTS = ["walk", "gym"] as const;
export type Shortcut = (typeof SHORTCUTS)[number];

// What she records from the Log: insulin and a blood reading open their sheets, a walk or the gym
// starts at once.
export function RecordSection({
  current,
  busy,
  onDose,
  onBlood,
  onStart,
  onExercise,
}: {
  current: Exercise | null;
  // A session is being started or stopped: neither is asked again until that is answered.
  busy: boolean;
  onDose: () => void;
  onBlood: () => void;
  onStart: (kind: Shortcut) => void;
  onExercise: (opening: ExerciseOpening) => void;
}) {
  const { t } = useSettings();
  return (
    <section className="record" aria-labelledby="record-title">
      <h2 id="record-title">{t("recordTitle")}</h2>
      {current ? (
        // A low in the middle of a walk is when she checks her blood most: side by side, one row.
        <div className="record-during">
          <button
            type="button"
            className="row-button add-dose"
            aria-label={t("addDose")}
            aria-haspopup="dialog"
            onClick={onDose}
          >
            <Icon name="insulin" size={20} />
            <span>{t("recordDose")}</span>
            <Icon name="plus" size={20} />
          </button>
          <button
            type="button"
            className="row-button add-blood"
            aria-label={t("glucoseAddBlood")}
            aria-haspopup="dialog"
            onClick={onBlood}
          >
            <Icon name="prick" size={20} />
            <span>{t("recordBlood")}</span>
            <Icon name="plus" size={20} />
          </button>
        </div>
      ) : (
        <>
          {/* All five in one row. */}
          <div className="tiles tiles-record">
            <button type="button" className="tile tile-dose" aria-haspopup="dialog" onClick={onDose}>
              <Icon name="insulin" size={26} />
              {t("recordDose")}
            </button>
            <button
              type="button"
              className="tile tile-blood"
              aria-label={t("glucoseAddBlood")}
              aria-haspopup="dialog"
              onClick={onBlood}
            >
              <Icon name="prick" size={26} />
              {t("recordBlood")}
            </button>
            {SHORTCUTS.map((kind) => (
              <button key={kind} type="button" className="tile tile-exercise" disabled={busy} onClick={() => onStart(kind)}>
                <Icon name={EXERCISE_ICON[kind]} size={26} />
                {t(`exercise_${kind}`)}
              </button>
            ))}
            <button type="button" className="tile tile-exercise" aria-haspopup="dialog" onClick={() => onExercise({ mode: "other" })}>
              <Icon name={EXERCISE_ICON.other} size={26} />
              {t("exercise_other")}
            </button>
          </div>
          <button
            type="button"
            className="button button-quiet button-small exercise-past"
            aria-haspopup="dialog"
            onClick={() => onExercise({ mode: "past" })}
          >
            <Icon name="plus" size={18} />
            {t("exerciseAddPast")}
          </button>
        </>
      )}
    </section>
  );
}

// The session going now. Past the longest a session can be, it says so instead of offering to stop it now.
export function RunningCard({
  session,
  now,
  busy,
  onStop,
  onOpen,
}: {
  session: Exercise;
  now: Date;
  busy: boolean;
  onStop: () => void;
  onOpen: () => void;
}) {
  const { t, language } = useSettings();
  const name = sessionName(session, t);
  return (
    <section className="card exercise-running" aria-label={`${name} · ${t("exerciseRunning")}`}>
      <div className="exercise-running-row">
        <button type="button" className="meal-row" aria-haspopup="dialog" onClick={onOpen}>
          <span className="meal-thumb exercise-mark">
            <Icon name={EXERCISE_ICON[session.kind]} />
          </span>
          <span className="item-text">
            <span className="item-name">{name}</span>
            <span className="item-meta">
              {t("exerciseSince", { time: formatTime(session.startedAt, language) })}
              <span className="exercise-elapsed">
                {canStopNow(session, now) ? duration(elapsedMinutes(session, now), t) : t("exerciseTooLong")}
              </span>
            </span>
          </span>
        </button>
        {canStopNow(session, now) ? (
          <button type="button" className="button button-primary exercise-stop" disabled={busy} onClick={onStop}>
            <Icon name="stop" size={20} />
            {t("exerciseStop")}
          </button>
        ) : (
          <button type="button" className="button button-secondary exercise-stop" aria-haspopup="dialog" onClick={onOpen}>
            {t("exerciseSetEnd")}
          </button>
        )}
      </div>
    </section>
  );
}
