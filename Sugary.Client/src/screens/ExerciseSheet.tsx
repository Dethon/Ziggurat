import { useEffect, useId, useState } from "react";
import { api } from "../api";
import { Icon } from "../components/Icon";
import { Sheet } from "../components/Sheet";
import { SheetError } from "../components/SheetError";
import type { After } from "../edit";
import { useEdit } from "../editing";
import { duration, endsLater, EXERCISE_ICON, MAX_MINUTES, MAX_NAME, MAX_NOTE, readMinutes } from "../exercise";
import { toLocalInput } from "../format";
import { exerciseRecord } from "../records";
import { useSettings } from "../settings";
import type { Exercise, ExerciseKind } from "../types";

const KINDS: ExerciseKind[] = ["walk", "gym", "other"];
// The lengths most sessions come in, a tap each; any other is typed.
const LENGTHS = [15, 30, 45, 60];

// What the sheet was opened for: another kind to start now, a session she already did, or one she
// recorded, to change or delete (a running one included, which can be given its end here).
export type ExerciseOpening = { mode: "other" } | { mode: "past" } | { mode: "edit"; session: Exercise };

export function ExerciseSheet({
  opening,
  onClose,
  onSaved,
  onElsewhere,
  onDelete,
}: {
  opening: ExerciseOpening;
  onClose: () => void;
  // Started says the session is running from now; saved, that it was added or changed.
  onSaved: (session: Exercise, how: "started" | "saved") => void;
  onElsewhere: After<Exercise>["elsewhere"];
  onDelete: (session: Exercise) => void;
}) {
  const { t } = useSettings();
  const starting = opening.mode === "other";
  // A session she already did most likely ended a little while ago; the time is hers to change. Her
  // minutes are never guessed: a new session's start empty. One to start now has its time when it starts.
  const edit = useEdit(
    exerciseRecord,
    opening.mode === "edit"
      ? { record: opening.session }
      : {
          blank: {
            kind: starting ? "other" : "walk",
            name: "",
            when: toLocalInput(new Date(Date.now() - 3_600_000).toISOString()),
            minutes: "",
            note: "",
          },
          create: (session) => api.createExercise(starting ? { ...session, startedAt: new Date().toISOString() } : session),
        },
  );
  const session = opening.mode === "edit" ? (edit.record ?? opening.session) : null;
  const { kind, name, when, minutes, note } = edit.fields;
  const [names, setNames] = useState<string[]>([]);
  const formId = useId();
  const minutesId = useId();

  useEffect(() => {
    api.exerciseNames().then(setNames, () => {});
  }, []);

  const named = kind !== "other" || name.trim() !== "";
  // A running session keeps running while its minutes are left empty.
  const keepsRunning = session?.endedAt === null && minutes.trim() === "";
  const read = starting || keepsRunning ? null : readMinutes(minutes);
  const later = typeof read === "number" && !!when && endsLater(new Date(when).toISOString(), read);
  const minutesProblem =
    typeof read === "string" && minutes.trim() !== "" ? t(read, { max: MAX_MINUTES }) : later ? t("exerciseEndsLater") : null;
  const ready = edit.canSave && named && (starting || (!!when && (keepsRunning || (typeof read === "number" && !later))));

  const title = starting ? "exerciseOtherTitle" : session ? "exerciseEditTitle" : "exercisePastTitle";

  return (
    <Sheet
      title={t(title)}
      onClose={onClose}
      footer={
        <button type="submit" form={formId} className="button button-primary button-big" disabled={!ready}>
          {t(starting ? "exerciseStartNow" : "exerciseSave")}
        </button>
      }
    >
      <form
        id={formId}
        className="sheet-form"
        onSubmit={(event) => {
          event.preventDefault();
          if (ready) {
            void edit.save({ saved: (saved) => onSaved(saved, starting ? "started" : "saved"), elsewhere: onElsewhere });
          }
        }}
      >
        {!starting && (
          <fieldset className="question">
            <legend>{t("exerciseKind")}</legend>
            <div className="segmented exercise-kinds">
              {KINDS.map((option) => (
                <button
                  key={option}
                  type="button"
                  className={`segment${kind === option ? " segment-on" : ""}`}
                  aria-pressed={kind === option}
                  onClick={() => edit.set({ kind: option })}
                >
                  <Icon name={EXERCISE_ICON[option]} size={20} />
                  {t(`exercise_${option}`)}
                </button>
              ))}
            </div>
          </fieldset>
        )}
        {kind === "other" && (
          <div className="exercise-name">
            <label className="field">
              <span className="field-label">{t("exerciseName")}</span>
              <input
                value={name}
                maxLength={MAX_NAME}
                placeholder={t("exerciseNamePlaceholder")}
                autoFocus={starting}
                onChange={(event) => edit.set({ name: event.target.value })}
              />
            </label>
            {names.length > 0 && (
              <div className="chips">
                {names.map((used) => (
                  <button
                    key={used}
                    type="button"
                    className={`chip${used === name.trim() ? " chip-on" : ""}`}
                    aria-pressed={used === name.trim()}
                    onClick={() => edit.set({ name: used })}
                  >
                    {used}
                  </button>
                ))}
              </div>
            )}
          </div>
        )}
        {!starting && (
          <>
            <label className="field">
              <span className="field-label">{t("exerciseStart")}</span>
              <input type="datetime-local" required value={when} onChange={(event) => edit.set({ when: event.target.value })} />
            </label>
            <div className="field">
              <label className="field-label" htmlFor={minutesId}>
                {t("exerciseMinutes")}
              </label>
              <input
                id={minutesId}
                inputMode="numeric"
                value={minutes}
                aria-invalid={minutesProblem !== null}
                onChange={(event) => edit.set({ minutes: event.target.value })}
              />
              <div className="chips" role="group" aria-label={t("exerciseMinutes")}>
                {LENGTHS.map((length) => (
                  <button
                    key={length}
                    type="button"
                    className={`chip${minutes.trim() === String(length) ? " chip-on" : ""}`}
                    aria-pressed={minutes.trim() === String(length)}
                    onClick={() => edit.set({ minutes: String(length) })}
                  >
                    {duration(length, t)}
                  </button>
                ))}
              </div>
              {session?.endedAt === null && <span className="muted small">{t("exerciseMinutesRunningHint")}</span>}
              {minutesProblem && (
                <span className="field-problem" role="alert">
                  {minutesProblem}
                </span>
              )}
            </div>
            <label className="field">
              <span className="field-label">{t("exerciseNote")}</span>
              <input
                value={note}
                maxLength={MAX_NOTE}
                placeholder={t("exerciseNotePlaceholder")}
                onChange={(event) => edit.set({ note: event.target.value })}
              />
            </label>
          </>
        )}
        <SheetError text={edit.error} />
        {session && (
          <button
            type="button"
            className="button button-quiet danger"
            disabled={edit.busy || edit.gone}
            onClick={() => onDelete(session)}
          >
            <Icon name="trash" size={20} />
            {t("deleteExercise")}
          </button>
        )}
      </form>
    </Sheet>
  );
}
