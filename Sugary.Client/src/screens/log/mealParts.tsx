import { formatGrams, isRange, type shownTotal } from "../../carbs";
import { Icon } from "../../components/Icon";
import { DOSE_ICON } from "../../dose";
import { formatDay, formatTime, formatUnits, rationText } from "../../format";
import { mealNames, sentence } from "../../meal";
import { useSettings } from "../../settings";
import type { Dose, Meal } from "../../types";

// What a meal's sheet shares, whether it is hers to change (MealSheet) or somebody else's to read (MealView).

export function mealTitle(meal: Meal, language: ReturnType<typeof useSettings>["language"]): string {
  return `${sentence(formatDay(new Date(meal.eatenAt), language))} · ${formatTime(meal.eatenAt, language)}`;
}

// The doses linked to a meal, as far as they are loaded, in the order they were taken.
export function linkedDoses(meal: Meal, doses: readonly Dose[]): Dose[] {
  return meal.doses
    .map((link) => doses.find((dose) => dose.id === link.id))
    .filter((dose): dose is Dose => dose !== undefined)
    .toSorted((a, b) => a.takenAt.localeCompare(b.takenAt));
}

// The other meals a shared dose was for, by their foods, or by how many where they are not loaded.
function sharedWith(dose: Dose, meal: Meal, meals: readonly Meal[], t: ReturnType<typeof useSettings>["t"]): string {
  const others = dose.mealIds.filter((id) => id !== meal.id);
  const named = others.map((id) => meals.find((m) => m.id === id)).filter((m): m is Meal => m !== undefined);
  return named.length === others.length ? named.map(mealNames).join(" · ")
    : others.length === 1 ? t("doseOtherMeal") : t("doseOtherMeals", { n: others.length });
}

export function MealFigures({ carbs }: { carbs: ReturnType<typeof shownTotal> }) {
  const { t, language, rationSize } = useSettings();
  return (
    <dl className="meal-figures">
      <div>
        <dt>{t("mealLogged")}</dt>
        <dd className="meal-logged">
          {formatGrams(carbs.best)}&nbsp;g
        </dd>
      </div>
      {isRange(carbs) && (
        <div>
          <dt>{t("mealRange")}</dt>
          <dd className="meal-range">
            {formatGrams(carbs.low)}–{formatGrams(carbs.high)}&nbsp;g
          </dd>
        </div>
      )}
      <div>
        <dt>{t("mealRations")}</dt>
        <dd>{rationText({ ...carbs, low: carbs.best, high: carbs.best }, rationSize, language, t)}</dd>
      </div>
    </dl>
  );
}

// One dose taken for the meal: how much, when, of which insulin, and the other meals it was also for.
export function MealDose({ dose, meal, meals }: { dose: Dose; meal: Meal; meals: readonly Meal[] }) {
  const { t, language } = useSettings();
  return (
    <>
      <span className={`dose-mark dose-mark-small dose-mark-${dose.kind}`}>
        <Icon name={DOSE_ICON[dose.kind]} size={18} />
      </span>
      <span className="item-text">
        <span className="item-name">{t("unitsCount", { n: formatUnits(dose.units, language) })}</span>
        <span className="item-meta">
          {formatTime(dose.takenAt, language)} · {t(`dose_${dose.kind}`)}
        </span>
        {dose.mealIds.length > 1 && <span className="item-meta">{t("doseSharedWith", { meals: sharedWith(dose, meal, meals, t) })}</span>}
      </span>
    </>
  );
}
