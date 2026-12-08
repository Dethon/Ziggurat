import { api } from "../../api";
import { fromLogged, shownTotal } from "../../carbs";
import { ItemLine } from "../../components/ItemRow";
import { OutcomeBadge } from "../../components/OutcomeBadge";
import { Sheet } from "../../components/Sheet";
import { useSettings } from "../../settings";
import type { Dose, Meal } from "../../types";
import { linkedDoses, MealDose, MealFigures, mealTitle } from "./mealParts";

// A meal of somebody else's log, opened to be read: what MealSheet shows, with nothing to press. It
// asks the server only for the photo (the server refuses a reader anything but a read).
export function MealView({
  meal,
  meals,
  doses,
  onClose,
}: {
  meal: Meal;
  meals: readonly Meal[];
  doses: readonly Dose[];
  onClose: () => void;
}) {
  const { t, language } = useSettings();
  const linked = linkedDoses(meal, doses);
  const items = meal.items.map(fromLogged);
  return (
    <Sheet title={mealTitle(meal, language)} onClose={onClose}>
      <div className="sheet-form">
        <MealFigures carbs={shownTotal(items)} />

        {meal.outcome !== "unknown" && (
          <section className="meal-read" aria-labelledby="meal-outcome-title">
            <h3 id="meal-outcome-title" className="field-label">
              {t("mealReadOutcome")}
            </h3>
            <OutcomeBadge meal={meal} />
          </section>
        )}

        {linked.length > 0 && (
          <section className="meal-doses" aria-labelledby="meal-doses-title">
            <h3 id="meal-doses-title" className="field-label">
              {t("mealDosesTitle")}
            </h3>
            <ul className="rows">
              {linked.map((dose) => (
                <li key={dose.id}>
                  <div className="row-link row-static meal-dose">
                    <MealDose dose={dose} meal={meal} meals={meals} />
                  </div>
                </li>
              ))}
            </ul>
          </section>
        )}

        <section className="meal-foods" aria-labelledby="meal-foods-title">
          <h3 id="meal-foods-title" className="field-label">
            {t("mealReadFoods")}
          </h3>
          <ul className="items">
            {items.map((item) => (
              <ItemLine key={item.id} item={item} />
            ))}
          </ul>
        </section>

        {meal.hasPhoto && <img className="meal-photo" src={api.photoUrl(meal.id)} alt="" />}

        {meal.notes && (
          <section className="meal-read" aria-labelledby="meal-notes-title">
            <h3 id="meal-notes-title" className="field-label">
              {t("notes")}
            </h3>
            <p className="day-note-read">{meal.notes}</p>
          </section>
        )}
      </div>
    </Sheet>
  );
}
