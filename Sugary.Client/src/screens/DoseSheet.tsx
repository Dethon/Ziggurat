import { useId, useMemo, useState } from "react";
import { api } from "../api";
import { Icon } from "../components/Icon";
import { MealThumb } from "../components/MealThumb";
import { Sheet } from "../components/Sheet";
import { SheetError } from "../components/SheetError";
import { UnitsControl } from "../components/UnitsControl";
import { doseStart, linkable, MAX_NOTE, MAX_UNITS, readUnits } from "../dose";
import type { Behind } from "../edit";
import { useEdit } from "../editing";
import { factsOf } from "../errors";
import { formatGrams, shownTotal } from "../carbs";
import { localDay } from "../cycle";
import { formatShortDay, formatTime, toLocalInput } from "../format";
import { mealNames } from "../meal";
import { doseRecord } from "../records";
import { useSettings } from "../settings";
import type { Dose, DoseKind, Meal } from "../types";

const KINDS: { kind: DoseKind; icon: "bolt" | "clock"; hint: "doseRapidHint" | "doseBasalHint" }[] = [
  { kind: "rapid", icon: "bolt", hint: "doseRapidHint" },
  { kind: "basal", icon: "clock", hint: "doseBasalHint" },
];

// A dose added on its own, or one she recorded opened to change or delete. A new dose's units always
// start empty, because the number recorded is only ever one she typed or stepped to; rapid is the usual kind and
// now the usual time, and both can be changed. An open dose starts from what she recorded.
export function DoseSheet({
  dose,
  forMeal,
  meals,
  onClose,
  onSaved,
  behind,
  onDelete,
}: {
  dose?: Dose;
  // A new dose added from this meal's sheet: it starts linked to the meal, at its time.
  forMeal?: Meal;
  // Her loaded meals, of which those of about a day either side of the dose are offered to link it to.
  meals: readonly Meal[];
  onClose: () => void;
  onSaved: (dose: Dose) => void;
  behind: Behind<Dose>;
  onDelete?: (dose: Dose) => void;
}) {
  const { t, language } = useSettings();
  const [start] = useState(() => doseStart(forMeal, new Date()));
  const edit = useEdit(
    doseRecord(language),
    dose
      ? { record: dose }
      : {
          blank: { units: "", kind: "rapid", when: toLocalInput(start.takenAt), note: "", mealIds: start.mealIds },
          create: api.createDose,
        },
  );
  const { units, kind, when, note, mealIds } = edit.fields;
  const linked = edit.record?.mealIds ?? start.mealIds;
  // Follows the time field, so changing when the dose was taken offers the meals around then.
  const offered = useMemo(() => linkable(meals, when ? new Date(when) : new Date(), linked), [meals, when, linked]);
  const formId = useId();
  const unitsId = useId();
  const read = readUnits(units);
  // Said once she has typed something, not while the field is still empty.
  const problem = typeof read === "string" && units.trim() !== "" ? t(read, { max: MAX_UNITS }) : null;
  const ready = edit.canSave && typeof read === "number" && !!when;

  // A meal that is gone is on no list to be taken off by her, and kept would have the dose refused again.
  async function reread(refused: unknown) {
    await behind.reread(refused);
    const gone = factsOf(refused, "meal-gone")?.mealIds ?? [];
    edit.set((now) => ({ mealIds: now.mealIds.filter((id) => !gone.includes(id)) }));
  }

  return (
    <Sheet
      title={t(dose ? "doseEditTitle" : "doseTitle")}
      onClose={onClose}
      footer={
        <button
          type="submit"
          form={formId}
          className="button button-primary button-big"
          disabled={!ready}
        >
          {t("saveDose")}
        </button>
      }
    >
      <form
        id={formId}
        className="sheet-form"
        onSubmit={(event) => {
          event.preventDefault();
          if (ready) {
            void edit.save({ ...behind, saved: onSaved, reread });
          }
        }}
      >
        <p className="muted small">{t("doseRecordHint")}</p>
        <div className="field">
          <label className="field-label" htmlFor={unitsId}>
            {t("doseUnits")}
          </label>
          <UnitsControl id={unitsId} text={units} invalid={problem !== null} onChange={(units) => edit.set({ units })} />
          {problem && (
            <span className="field-problem" role="alert">
              {problem}
            </span>
          )}
        </div>
        <fieldset className="question">
          <legend>{t("doseKind")}</legend>
          <div className="segmented dose-kinds">
            {KINDS.map((option) => (
              <button
                key={option.kind}
                type="button"
                className={`segment dose-kind dose-kind-${option.kind}${kind === option.kind ? " segment-on" : ""}`}
                aria-pressed={kind === option.kind}
                onClick={() => edit.set({ kind: option.kind })}
              >
                <Icon name={option.icon} size={20} />
                <span className="dose-kind-text">
                  {t(`dose_${option.kind}`)}
                  <small>{t(option.hint)}</small>
                </span>
              </button>
            ))}
          </div>
        </fieldset>
        <label className="field">
          <span className="field-label">{t("when")}</span>
          <input type="datetime-local" required value={when} onChange={(event) => edit.set({ when: event.target.value })} />
        </label>
        {offered.length > 0 && (
          <MealChoice
            meals={offered}
            chosen={mealIds}
            takenAt={when}
            onToggle={(id) => edit.set({ mealIds: mealIds.includes(id) ? mealIds.filter((m) => m !== id) : [...mealIds, id] })}
            onNone={() => edit.set({ mealIds: [] })}
          />
        )}
        <label className="field">
          <span className="field-label">{t("doseNote")}</span>
          <input
            value={note}
            maxLength={MAX_NOTE}
            placeholder={t("doseNotePlaceholder")}
            onChange={(event) => edit.set({ note: event.target.value })}
          />
        </label>
        <SheetError text={edit.error} />
        {dose && onDelete && (
          <button
            type="button"
            className="button button-quiet danger"
            disabled={edit.busy || edit.gone}
            onClick={() => onDelete(edit.record ?? dose)}
          >
            <Icon name="trash" size={20} />
            {t("deleteDose")}
          </button>
        )}
      </form>
    </Sheet>
  );
}

// How many of the closest meals are on show before she asks for the rest.
const CLOSEST = 3;

// The meals a dose is for, picked from the meals around it, the closest first: each as the Log draws
// it, with its photo, its foods and its time, and "no meal" above them all. One bolus can cover
// several, a meal and the dessert after it, so each is ticked on and off by itself.
function MealChoice({
  meals,
  chosen,
  takenAt,
  onToggle,
  onNone,
}: {
  meals: readonly Meal[];
  chosen: readonly string[];
  takenAt: string;
  onToggle: (mealId: string) => void;
  onNone: () => void;
}) {
  const { t, language } = useSettings();
  const [all, setAll] = useState(false);
  // The chosen meals stay on show however far down the list they are.
  const shown = all ? meals : meals.filter((meal, index) => index < CLOSEST || chosen.includes(meal.id));
  const doseDay = takenAt ? localDay(new Date(takenAt)) : null;

  return (
    <fieldset className="question">
      <legend>{t("doseMeal")}</legend>
      <p className="muted small">{t("doseMealHint")}</p>
      <ul className="meal-choices">
        <li>
          <button
            type="button"
            className={`meal-choice${chosen.length === 0 ? " meal-choice-on" : ""}`}
            aria-pressed={chosen.length === 0}
            onClick={onNone}
          >
            <span className="meal-thumb meal-thumb-empty">
              <Icon name="minus" />
            </span>
            <span className="item-text">
              <span className="item-name">{t("doseNoMeal")}</span>
            </span>
            <span className="meal-choice-tick" aria-hidden="true">
              <Icon name="check" size={22} />
            </span>
          </button>
        </li>
        {shown.map((meal) => {
          const on = chosen.includes(meal.id);
          const day = localDay(new Date(meal.eatenAt)) === doseDay ? null : formatShortDay(meal.eatenAt, language);
          return (
            <li key={meal.id}>
              <button
                type="button"
                className={`meal-choice${on ? " meal-choice-on" : ""}`}
                aria-pressed={on}
                onClick={() => onToggle(meal.id)}
              >
                <MealThumb meal={meal} />
                <span className="item-text">
                  <span className="item-name">{mealNames(meal)}</span>
                  <span className="item-meta">
                    {day ? `${day} · ` : ""}
                    {formatTime(meal.eatenAt, language)} · {formatGrams(shownTotal(meal.items).best)}&nbsp;g
                  </span>
                </span>
                <span className="meal-choice-tick" aria-hidden="true">
              <Icon name="check" size={22} />
            </span>
              </button>
            </li>
          );
        })}
      </ul>
      {shown.length < meals.length && (
        <button type="button" className="button button-quiet" onClick={() => setAll(true)}>
          <Icon name="chevron" size={20} />
          {t("doseMealMore", { n: meals.length - shown.length })}
        </button>
      )}
    </fieldset>
  );
}
