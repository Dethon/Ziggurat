import { formatGrams, shownTotal } from "../../carbs";
import { Icon } from "../../components/Icon";
import { MealThumb } from "../../components/MealThumb";
import { formatTime } from "../../format";
import { OUTCOME_ICON } from "../../log";
import { mealNames } from "../../meal";
import { useSettings } from "../../settings";
import type { Meal, Outcome } from "../../types";
import { RECORDED } from "./recorded";

// The meals whose outcome is due, each noted with one tap.
export function PendingSection({
  pending,
  onOpen,
  onRecord,
}: {
  pending: readonly Meal[];
  onOpen: (id: string) => void;
  onRecord: (meal: Meal, outcome: Outcome) => void;
}) {
  const { t, language } = useSettings();
  return (
    <section className="pending" aria-labelledby="pending-title">
      <div>
        <h2 id="pending-title" className="section-title">
          {t("logPendingTitle")}
        </h2>
        <p className="muted small">{t("logPendingHint")}</p>
      </div>
      {pending.map((meal) => {
        const carbs = shownTotal(meal.items);
        return (
          <article key={meal.id} className="card pending-card" aria-label={mealNames(meal)}>
            <button type="button" className="meal-row" onClick={() => onOpen(meal.id)}>
              <MealThumb meal={meal} />
              <span className="item-text">
                <span className="item-name">{mealNames(meal)}</span>
                <span className="item-meta">{formatTime(meal.eatenAt, language)}</span>
              </span>
              <span className="item-grams">{formatGrams(carbs.best)}&nbsp;g</span>
            </button>
            <div className="outcome-buttons" role="group" aria-label={t("outcomeTitle")}>
              {RECORDED.map((outcome) => (
                <button
                  key={outcome}
                  type="button"
                  className={`outcome-button outcome-button-${outcome}`}
                  onClick={() => onRecord(meal, outcome)}
                >
                  <Icon name={OUTCOME_ICON[outcome]} size={20} />
                  {t(`outcome_${outcome}`)}
                </button>
              ))}
            </div>
          </article>
        );
      })}
    </section>
  );
}
