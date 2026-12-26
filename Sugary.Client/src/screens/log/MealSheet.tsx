import { useState } from "react";
import { api } from "../../api";
import { shownTotal } from "../../carbs";
import { useConfirm } from "../../components/Confirm";
import { Icon } from "../../components/Icon";
import { ItemRow } from "../../components/ItemRow";
import { PortionSheet } from "../../components/PortionSheet";
import { Sheet } from "../../components/Sheet";
import { SheetError } from "../../components/SheetError";
import type { After } from "../../edit";
import { useEdit } from "../../editing";
import { OUTCOME_ICON } from "../../log";
import { mealRecord } from "../../records";
import type { Revision } from "../../revise";
import { useSettings } from "../../settings";
import { useToast } from "../../toast";
import type { Dose, DraftItem, Meal } from "../../types";
import { DoseSheet } from "../DoseSheet";
import { FoodsSheet } from "../FoodsSheet";
import { ManualSheet } from "../ManualSheet";
import { PackagedSheet } from "../PackagedSheet";
import { ReviseSheet } from "../ReviseSheet";
import { linkedDoses, MealDose, MealFigures, mealTitle } from "./mealParts";
import { RECORDED } from "./recorded";

// A logged meal opened from the Log: its outcome, doses, foods, notes and time, saved together.
export function MealSheet({
  meal,
  estimates,
  labels,
  meals,
  doses,
  onDoseSaved,
  onDoseElsewhere,
  onDoseDelete,
  onClose,
  onElsewhere,
  onChanged,
}: {
  // As the list behind the sheet has it, its doses among it.
  meal: Meal;
  estimates: boolean;
  labels: boolean;
  meals: readonly Meal[];
  doses: readonly Dose[];
  onDoseSaved: (dose: Dose) => void;
  onDoseElsewhere: After<Dose>["elsewhere"];
  onDoseDelete: (dose: Dose) => void;
  onClose: () => void;
  onElsewhere: After<Meal>["elsewhere"];
  onChanged: () => void;
}) {
  const { t, language } = useSettings();
  const [doseOpen, setDoseOpen] = useState<Dose | "new" | null>(null);
  const linked = linkedDoses(meal, doses);
  const [confirm, confirming] = useConfirm();
  // Its foods are changed here too, half of what she shared say, and kept with the rest on Save.
  const edit = useEdit(mealRecord, { record: meal });
  const { when, outcome, notes, items } = edit.fields;
  const [editing, setEditing] = useState<string | null>(null);
  const [adding, setAdding] = useState<"foods" | "packaged" | "manual" | null>(null);
  // The model asked about the meal again, and what about.
  const [revising, setRevising] = useState<Revision | null>(null);
  const add = (item: DraftItem) => {
    edit.set((now) => ({ items: [...now.items, item] }));
    setAdding(null);
  };
  const editingItem = items.find((item) => item.id === editing) ?? null;
  const toast = useToast();
  const carbs = shownTotal(items);

  function saved() {
    toast({ text: t("mealChangesSaved") });
    onChanged();
  }

  // Closed with a change not saved, a food halved or a correction taken, it asks before it goes.
  async function leave() {
    if (
      !edit.changed ||
      edit.gone ||
      (await confirm({ title: t("editDiscardTitle"), body: t("editDiscardBody"), confirm: t("editDiscardYes"), cancel: t("editDiscardNo") }))
    ) {
      onClose();
    }
  }

  return (
    <Sheet
      title={mealTitle(meal, language)}
      onClose={() => void leave()}
      footer={
        <button
          type="button"
          className="button button-primary button-big"
          disabled={!edit.canSave}
          onClick={() => void edit.save({ saved, elsewhere: onElsewhere })}
        >
          {t("saveChanges")}
        </button>
      }
    >
      <div className="sheet-form">
        <MealFigures carbs={carbs} />

        <fieldset className="question">
          <legend>{t("outcomeTitle")}</legend>
          <div className="outcome-buttons">
            {RECORDED.map((option) => (
              <button
                key={option}
                type="button"
                className={`outcome-button outcome-button-${option}`}
                aria-pressed={outcome === option}
                onClick={() => edit.set({ outcome: option })}
              >
                <Icon name={OUTCOME_ICON[option]} size={20} />
                {t(`outcome_${option}`)}
              </button>
            ))}
          </div>
          {outcome === "unknown" ? (
            <p className="muted small outcome-none">{t("outcome_unknown")}</p>
          ) : (
            <button type="button" className="button button-quiet button-small outcome-none" onClick={() => edit.set({ outcome: "unknown" })}>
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
                    <MealDose dose={dose} meal={meal} meals={meals} />
                    <Icon name="chevronRight" size={20} />
                  </button>
                </li>
              ))}
            </ul>
          )}
          <button
            type="button"
            className="button button-secondary meal-dose-add"
            aria-haspopup="dialog"
            disabled={edit.gone}
            onClick={() => setDoseOpen("new")}
          >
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
            onChange={(event) => edit.set({ notes: event.target.value })}
          />
        </label>
        <label className="field">
          <span className="field-label">{t("when")}</span>
          <input type="datetime-local" value={when} onChange={(event) => edit.set({ when: event.target.value })} />
        </label>

        <SheetError text={edit.error} />
        <button
          type="button"
          className="button button-quiet danger"
          disabled={edit.busy || edit.gone}
          onClick={async () => {
            const body = meal.doses.length > 0 ? t("deleteBodyDoses") : t("deleteBody");
            if (await confirm({ title: t("deleteTitle"), body, confirm: t("deleteMeal") })) {
              void edit.run(() => api.deleteMeal(meal.id), onChanged);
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
          onChange={(next) => edit.set((now) => ({ items: now.items.map((item) => (item.id === next.id ? next : item)) }))}
          // A meal keeps one food at least; the whole meal goes from Delete.
          onRemove={
            items.length > 1
              ? () => {
                  edit.set((now) => ({ items: now.items.filter((item) => item.id !== editingItem.id) }));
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
            edit.set({ items: next });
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
          onElsewhere={onDoseElsewhere}
          onDelete={(dose) => {
            setDoseOpen(null);
            onDoseDelete(dose);
          }}
        />
      )}
    </Sheet>
  );
}
