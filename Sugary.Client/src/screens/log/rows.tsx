import type { ReactNode } from "react";
import { Icon } from "../../components/Icon";
import { DOSE_ICON } from "../../dose";
import { duration, elapsedMinutes, EXERCISE_ICON, sessionMinutes, sessionName } from "../../exercise";
import { formatTime, formatUnits } from "../../format";
import { formatGlucose, UNIT_LABEL } from "../../glucose";
import { rapidUnits } from "../../log";
import { useSettings } from "../../settings";
import type { BloodReading, Dose, Exercise, GlucoseUnit, Meal } from "../../types";

// The rapid insulin she took for a meal, beside its time, drawn as a rapid dose is; a dose she took
// for other meals too is counted whole and said to be shared.
export function MealInsulin({ meal }: { meal: Meal }) {
  const { t, language } = useSettings();
  const units = rapidUnits(meal);
  if (units === 0) {
    return null;
  }
  const shown = formatUnits(units, language);
  const shared = meal.doses.some((dose) => dose.kind === "rapid" && dose.shared);
  const spoken = t("mealInsulinSpoken", { n: shown });
  return (
    <span className="meal-insulin" aria-label={shared ? `${spoken}, ${t("doseShared")}` : spoken}>
      <Icon name="bolt" size={16} />
      {t("unitsCount", { n: shown })}
      {shared && <span className="meal-insulin-shared">{t("doseShared")}</span>}
    </span>
  );
}

// A row of the day opens its sheet, or, in somebody else's log, is drawn the same with nothing to press.
export function Row({ className, onOpen, children }: { className: string; onOpen?: () => void; children: ReactNode }) {
  return onOpen ? (
    <button type="button" className={className} aria-haspopup="dialog" onClick={onOpen}>
      {children}
    </button>
  ) : (
    <div className={`${className} row-static`}>{children}</div>
  );
}

// Rapid and basal are told apart three ways: the word, a bolt or a clock, and the mark's tint.
export function DoseRow({ dose, onOpen }: { dose: Dose; onOpen?: () => void }) {
  const { t, language } = useSettings();
  return (
    <Row className={`meal-row dose-row dose-${dose.kind}`} onOpen={onOpen}>
      <span className={`meal-thumb dose-mark dose-mark-${dose.kind}`}>
        <Icon name={DOSE_ICON[dose.kind]} />
      </span>
      <span className="item-text">
        <span className="item-name">{t("unitsCount", { n: formatUnits(dose.units, language) })}</span>
        <span className="item-meta">
          {formatTime(dose.takenAt, language)}
          <span className="dose-kind-word">{t(`dose_${dose.kind}`)}</span>
          {dose.note && <span className="dose-note">{dose.note}</span>}
        </span>
      </span>
    </Row>
  );
}

// A finger-prick, always with its unit.
export function BloodRow({ reading, unit, onOpen }: { reading: BloodReading; unit: GlucoseUnit; onOpen?: () => void }) {
  const { t, language } = useSettings();
  return (
    <Row className="meal-row blood-row" onOpen={onOpen}>
      <span className="meal-thumb blood-mark">
        <Icon name="prick" />
      </span>
      <span className="item-text">
        <span className="item-name">
          {formatGlucose(reading.mgPerDl, unit, language)} {UNIT_LABEL[unit]}
        </span>
        <span className="item-meta">
          {formatTime(reading.measuredAt, language)}
          <span className="dose-kind-word">{t("bloodShort")}</span>
          {reading.note && <span className="dose-note">{reading.note}</span>}
        </span>
      </span>
    </Row>
  );
}

export function ExerciseRow({ session, now, onOpen }: { session: Exercise; now: Date; onOpen?: () => void }) {
  const { t, language } = useSettings();
  const minutes = sessionMinutes(session);
  return (
    <Row className="meal-row exercise-row" onOpen={onOpen}>
      <span className="meal-thumb exercise-mark">
        <Icon name={EXERCISE_ICON[session.kind]} />
      </span>
      <span className="item-text">
        <span className="item-name">{sessionName(session, t)}</span>
        <span className="item-meta">
          {session.endedAt === null
            ? formatTime(session.startedAt, language)
            : t("exerciseRange", {
                start: formatTime(session.startedAt, language),
                end: formatTime(session.endedAt, language),
              })}
          {session.note && <span className="dose-note">{session.note}</span>}
        </span>
      </span>
      <span className="item-carbs">
        <span className="item-grams">{duration(minutes ?? elapsedMinutes(session, now), t)}</span>
        {minutes === null && <span className="item-best">{t("exerciseRunning")}</span>}
      </span>
    </Row>
  );
}
