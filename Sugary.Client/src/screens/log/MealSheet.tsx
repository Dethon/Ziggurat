import { useState } from "react";
import { api } from "../../api";
import { formatGrams, fromLogged, isRange, shownTotal, toMealItem } from "../../carbs";
import { useConfirm } from "../../components/Confirm";
import { Icon } from "../../components/Icon";
import { ItemRow } from "../../components/ItemRow";
import { PortionSheet } from "../../components/PortionSheet";
import { Sheet } from "../../components/Sheet";
import { DOSE_ICON } from "../../dose";
import { errorMessage } from "../../errors";
import { formatDay, formatTime, formatUnits, rationText, toLocalInput } from "../../format";
import { mealEdited, OUTCOME_ICON } from "../../log";
import { mealNames, sentence } from "../../meal";
import type { Revision } from "../../revise";
import { useSettings } from "../../settings";
import { useToast } from "../../toast";
import type { Dose, DraftItem, Meal } from "../../types";
import { DoseSheet } from "../DoseSheet";
import { FoodsSheet } from "../FoodsSheet";
import { ManualSheet } from "../ManualSheet";
import { PackagedSheet } from "../PackagedSheet";
import { ReviseSheet } from "../ReviseSheet";
import { asSaved, RECORDED } from "./recorded";

// The other meals a shared dose was for, by their foods, or by how many where they are not loaded.
function sharedWith(dose: Dose, meal: Meal, meals: readonly Meal[], t: ReturnType<typeof useSettings>["t"]): string {
  const others = dose.mealIds.filter((id) => id !== meal.id);
  const named = others.map((id) => meals.find((m) => m.id === id)).filter((m): m is Meal => m !== undefined);
  return named.length === others.length ? named.map(mealNames).join(" · ")
    : others.length === 1 ? t("doseOtherMeal") : t("doseOtherMeals", { n: others.length });
}

// A logged meal opened from the Log: its outcome, doses, foods, notes and time, saved together.
export function MealSheet({
  meal,
  estimates,
  labels,
  meals,
  doses,
  onDoseSaved,
  onDoseDelete,
  onClose,
  onChanged,
}: {
  meal: Meal;
  estimates: boolean;
  labels: boolean;
  meals: readonly Meal[];
  doses: readonly Dose[];
  onDoseSaved: (dose: Dose) => void;
  onDoseDelete: (dose: Dose) => void;
  onClose: () => void;
  onChanged: () => void;
}) {
  const { t, language, rationSize } = useSettings();
  const [doseOpen, setDoseOpen] = useState<Dose | "new" | null>(null);
  const linked = meal.doses
    .map((link) => doses.find((dose) => dose.id === link.id))
    .filter((dose): dose is Dose => dose !== undefined)
    .toSorted((a, b) => a.takenAt.localeCompare(b.takenAt));
  const [confirm, confirming] = useConfirm();
  const [when, setWhen] = useState(() => toLocalInput(meal.eatenAt));
  const [outcome, setOutcome] = useState(meal.outcome);
  const [notes, setNotes] = useState(meal.notes ?? "");
  // Its foods as she is changing them, half of what she shared say, kept with the rest on Save.
  const [items, setItems] = useState(() => meal.items.map(fromLogged));
  const [editing, setEditing] = useState<string | null>(null);
  const [adding, setAdding] = useState<"foods" | "packaged" | "manual" | null>(null);
  // The model asked about the meal again, and what about.
  const [revising, setRevising] = useState<Revision | null>(null);
  const add = (item: DraftItem) => {
    setItems((current) => [...current, item]);
    setAdding(null);
  };
  const editingItem = items.find((item) => item.id === editing) ?? null;
  const toast = useToast();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const carbs = shownTotal(items);

  async function run(work: () => Promise<unknown>) {
    setBusy(true);
    try {
      await work();
      onChanged();
    } catch (failure) {
      setError(errorMessage(failure, t, "save"));
      setBusy(false);
    }
  }

  const save = () =>
    run(async () => {
      await api.updateMeal(
        meal.id,
        {
          ...asSaved(meal, outcome),
          eatenAt: when ? new Date(when).toISOString() : meal.eatenAt,
          notes: notes.trim() || null,
          items: items.map(toMealItem),
        },
        asSaved(meal, meal.outcome),
      );
      toast({ text: t("mealChangesSaved") });
    });

  // Save waits for a change; closed with one not saved, a food halved or a correction taken, it
  // asks before it goes.
  const unsaved = mealEdited(meal, { items, notes, when, outcome });
  async function leave() {
    if (
      !unsaved ||
      (await confirm({ title: t("editDiscardTitle"), body: t("editDiscardBody"), confirm: t("editDiscardYes"), cancel: t("editDiscardNo") }))
    ) {
      onClose();
    }
  }

  return (
    <Sheet
      title={`${sentence(formatDay(new Date(meal.eatenAt), language))} · ${formatTime(meal.eatenAt, language)}`}
      onClose={() => void leave()}
      footer={
        <button type="button" className="button button-primary button-big" disabled={busy || !unsaved} onClick={save}>
          {t("saveChanges")}
        </button>
      }
    >
      <div className="sheet-form">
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

        <fieldset className="question">
          <legend>{t("outcomeTitle")}</legend>
          <div className="outcome-buttons">
            {RECORDED.map((option) => (
              <button
                key={option}
                type="button"
                className={`outcome-button outcome-button-${option}`}
                aria-pressed={outcome === option}
                onClick={() => setOutcome(option)}
              >
                <Icon name={OUTCOME_ICON[option]} size={20} />
                {t(`outcome_${option}`)}
              </button>
            ))}
          </div>
          {outcome === "unknown" ? (
            <p className="muted small outcome-none">{t("outcome_unknown")}</p>
          ) : (
            <button type="button" className="button button-quiet button-small outcome-none" onClick={() => setOutcome("unknown")}>
              {t("outcomeClear")}
            </button>
          )}
        </fieldset>

        <section className="meal-doses" aria-labelledby="meal-doses-title">
          <h3 id="meal-doses-title" className="field-label">
            {t("mealDosesTitle")}
          </h3>
          {linked.length > 0 && (
            <ul className="rows">
              {linked.map((dose) => (
                <li key={dose.id}>
                  <button type="button" className="row-link meal-dose" aria-haspopup="dialog" onClick={() => setDoseOpen(dose)}>
                    <span className={`dose-mark dose-mark-small dose-mark-${dose.kind}`}>
                      <Icon name={DOSE_ICON[dose.kind]} size={18} />
                    </span>
                    <span className="item-text">
                      <span className="item-name">{t("unitsCount", { n: formatUnits(dose.units, language) })}</span>
                      <span className="item-meta">
                        {formatTime(dose.takenAt, language)} · {t(`dose_${dose.kind}`)}
                      </span>
                      {dose.mealIds.length > 1 && (
                        <span className="item-meta">{t("doseSharedWith", { meals: sharedWith(dose, meal, meals, t) })}</span>
                      )}
                    </span>
                    <Icon name="chevronRight" size={20} />
                  </button>
                </li>
              ))}
            </ul>
          )}
          <button type="button" className="button button-secondary meal-dose-add" aria-haspopup="dialog" onClick={() => setDoseOpen("new")}>
            <Icon name="plus" size={20} />
            {t("mealAddDose")}
          </button>
        </section>

        <section className="meal-foods" aria-labelledby="meal-foods-title">
          <h3 id="meal-foods-title" className="field-label">
            {t("itemsTitle")}
          </h3>
          <ul className="items">
            {items.map((item) => (
              <ItemRow key={item.id} item={item} onOpen={() => setEditing(item.id)} />
            ))}
          </ul>
          {estimates && items.some((item) => item.source === "estimate") && (
            <button type="button" className="row-button" aria-haspopup="dialog" onClick={() => setRevising({ kind: "meal" })}>
              <Icon name="pencil" size={20} />
              <span>{t("correctionToggle")}</span>
              <Icon name="chevronRight" size={20} />
            </button>
          )}
        </section>
        <section className="add-more" aria-labelledby="meal-add-title">
          <h3 id="meal-add-title" className="field-label">
            {t("addMore")}
          </h3>
          {estimates && (
            <button type="button" className="row-button" aria-haspopup="dialog" onClick={() => setRevising({ kind: "add" })}>
              <Icon name="camera" size={20} />
              <span>{t("reviseAdd")}</span>
              <Icon name="chevronRight" size={20} />
            </button>
          )}
          <div className="tiles">
            <button type="button" className="tile" aria-haspopup="dialog" onClick={() => setAdding("foods")}>
              <Icon name="jar" size={26} />
              {t("myFoods")}
            </button>
            <button type="button" className="tile" aria-haspopup="dialog" onClick={() => setAdding("packaged")}>
              <Icon name="barcode" size={26} />
              {t(labels ? "packaged" : "packagedHintBarcode")}
            </button>
            <button type="button" className="tile" aria-haspopup="dialog" onClick={() => setAdding("manual")}>
              <Icon name="pencil" size={26} />
              {t("manual")}
            </button>
          </div>
        </section>

        {meal.hasPhoto && <img className="meal-photo" src={api.photoUrl(meal.id)} alt="" />}

        <label className="field">
          <span className="field-label">{t("notes")}</span>
          <textarea
            rows={3}
            value={notes}
            placeholder={t("notesPlaceholder")}
            onChange={(event) => setNotes(event.target.value)}
          />
        </label>
        <label className="field">
          <span className="field-label">{t("when")}</span>
          <input type="datetime-local" value={when} onChange={(event) => setWhen(event.target.value)} />
        </label>

        {error && (
          <p className="notice notice-error" role="alert">
            <Icon name="alert" size={18} /> <span>{error}</span>
          </p>
        )}
        <button
          type="button"
          className="button button-quiet danger"
          disabled={busy}
          onClick={async () => {
            const body = meal.doses.length > 0 ? t("deleteBodyDoses") : t("deleteBody");
            if (await confirm({ title: t("deleteTitle"), body, confirm: t("deleteMeal") })) {
              void run(() => api.deleteMeal(meal.id));
            }
          }}
        >
          <Icon name="trash" size={20} />
          {t("deleteMeal")}
        </button>
      </div>
      {confirming}
      {editingItem && (
        <PortionSheet
          item={editingItem}
          onChange={(next) => setItems((current) => current.map((item) => (item.id === next.id ? next : item)))}
          // A meal keeps one food at least; the whole meal goes from Delete.
          onRemove={
            items.length > 1
              ? () => {
                  setItems((current) => current.filter((item) => item.id !== editingItem.id));
                  setEditing(null);
                }
              : undefined
          }
          // Only the model's own foods: a label's or her pantry's numbers are exact, and would be lost.
          onAsk={
            estimates && editingItem.source === "estimate" ? () => setRevising({ kind: "food", id: editingItem.id }) : undefined
          }
          onClose={() => setEditing(null)}
        />
      )}
      {revising && (
        <ReviseSheet
          revision={revising}
          meal={meal}
          items={items}
          onApply={(next) => {
            setItems(next);
            setRevising(null);
            setEditing(null);
          }}
          onClose={() => setRevising(null)}
        />
      )}
      {adding === "foods" && <FoodsSheet labels={labels} estimates={estimates} onClose={() => setAdding(null)} onAdd={add} />}
      {adding === "packaged" && <PackagedSheet labels={labels} onClose={() => setAdding(null)} onAdd={add} />}
      {adding === "manual" && <ManualSheet onClose={() => setAdding(null)} onAdd={add} />}
      {doseOpen && (
        <DoseSheet
          dose={doseOpen === "new" ? undefined : doseOpen}
          forMeal={doseOpen === "new" ? meal : undefined}
          meals={meals}
          onClose={() => setDoseOpen(null)}
          onSaved={(dose) => {
            setDoseOpen(null);
            onDoseSaved(dose);
          }}
          onDelete={(dose) => {
            setDoseOpen(null);
            onDoseDelete(dose);
          }}
        />
      )}
    </Sheet>
  );
}
