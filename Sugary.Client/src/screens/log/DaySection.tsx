import { formatGrams, shownTotal } from "../../carbs";
import { localDay } from "../../cycle";
import { Icon } from "../../components/Icon";
import { MealThumb } from "../../components/MealThumb";
import { OutcomeBadge } from "../../components/OutcomeBadge";
import { formatDay, formatTime, formatUnits, rationCount } from "../../format";
import { attachedDoses, dayKey, dayUnits, insulinBelow, onPeriod, type Day } from "../../log";
import { mealNames } from "../../meal";
import { useSettings } from "../../settings";
import type { BloodReading, Dose, Exercise, GlucoseUnit, Meal, Period } from "../../types";
import { BloodRow, DoseRow, ExerciseRow, MealInsulin, Row } from "./rows";

// One day of the Log: its totals, whether it was a period day, and its entries, each opening its sheet.
// In a read-only log a meal alone opens, to be read (MealView): the rest say everything on their row.
export function DaySection({
  day,
  periods,
  now,
  unit,
  readOnly,
  onMeal,
  onDose,
  onBlood,
  onExercise,
}: {
  day: Day;
  periods: readonly Period[];
  now: Date;
  unit: GlucoseUnit | null;
  readOnly: boolean;
  onMeal: (meal: Meal) => void;
  onDose: (dose: Dose) => void;
  onBlood: (reading: BloodReading) => void;
  onExercise: (session: Exercise) => void;
}) {
  const { t, language, rationSize } = useSettings();

  function dayLabel(date: Date): string {
    const today = new Date();
    const yesterday = new Date(today.getFullYear(), today.getMonth(), today.getDate() - 1);
    if (dayKey(date) === dayKey(today)) {
      return t("today");
    }
    if (dayKey(date) === dayKey(yesterday)) {
      return t("yesterday");
    }
    return formatDay(date, language);
  }

  const attached = attachedDoses(day.entries);
  const units = dayUnits(day.entries);
  return (
    <section className="day" aria-label={dayLabel(day.date)}>
      <header className="day-header">
        <h2>{dayLabel(day.date)}</h2>
        {onPeriod(day.date, periods, localDay(now)) && (
          <span className="day-period">
            <Icon name="drop" size={14} />
            {t("logPeriodDay")}
          </span>
        )}
        <span className="day-totals">
          <span className="day-total">
            {t("dayTotal", {
              n: day.entries.reduce((sum, entry) => sum + (entry.type === "meal" ? shownTotal(entry.meal.items).best : 0), 0),
            })}
          </span>
          {units > 0 && <span className="day-units">{t("dayUnits", { n: formatUnits(units, language) })}</span>}
        </span>
      </header>
      <ul className="card meals">
        {day.entries.map((entry) => {
          if (entry.type === "exercise") {
            return (
              <li key={entry.id}>
                <ExerciseRow session={entry.session} now={now} onOpen={readOnly ? undefined : () => onExercise(entry.session)} />
              </li>
            );
          }
          if (entry.type === "blood") {
            return (
              <li key={entry.id}>
                <BloodRow reading={entry.reading} unit={unit ?? "mgdl"} onOpen={readOnly ? undefined : () => onBlood(entry.reading)} />
              </li>
            );
          }
          if (entry.type === "dose") {
            // Under the meal it was taken for, drawn smaller and joined to it, as part of that meal.
            return (
              <li key={entry.id} className={attached.has(entry.id) ? "dose-attached" : undefined}>
                <DoseRow dose={entry.dose} onOpen={readOnly ? undefined : () => onDose(entry.dose)} />
              </li>
            );
          }
          const meal = entry.meal;
          const carbs = shownTotal(meal.items);
          return (
            <li key={meal.id}>
              <Row className="meal-row" onOpen={() => onMeal(meal)}>
                <MealThumb meal={meal} />
                <span className="item-text">
                  <span className="item-name">{mealNames(meal)}</span>
                  <span className="item-meta">
                    {formatTime(meal.eatenAt, language)}
                    <OutcomeBadge meal={meal} />
                    {!insulinBelow(meal, attached) && <MealInsulin meal={meal} />}
                  </span>
                </span>
                <span className="item-carbs">
                  <span className="item-grams">{formatGrams(carbs.best)}&nbsp;g</span>
                  <span className="item-best">{rationCount(carbs.best, rationSize, language, t)}</span>
                </span>
              </Row>
            </li>
          );
        })}
      </ul>
    </section>
  );
}
