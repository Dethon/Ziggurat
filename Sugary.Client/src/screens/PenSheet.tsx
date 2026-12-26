import { useId } from "react";
import { Icon } from "../components/Icon";
import { Sheet } from "../components/Sheet";
import { SheetError } from "../components/SheetError";
import type { After, Opening } from "../edit";
import { useEdit } from "../editing";
import { MAX_INSULIN, MAX_PEN_DAYS, penProblem } from "../pens";
import { penRecord, type PenFields } from "../records";
import { useSettings } from "../settings";
import type { Pen, SavePen } from "../types";

// A kind's first pen, or the open one opened to correct or delete. The day and how long it lasts
// are hers: the hint only says where the number comes from.
export function PenSheet({
  opening,
  today,
  onClose,
  onSaved,
  onElsewhere,
  onDelete,
}: {
  opening: Opening<Pen, PenFields, SavePen>;
  today: string;
  onClose: () => void;
  onSaved: () => void;
  onElsewhere: After<Pen>["elsewhere"];
  onDelete?: (pen: Pen) => void;
}) {
  const { t } = useSettings();
  const edit = useEdit(penRecord, opening);
  const { kind, insulin, openedOn, days } = edit.fields;
  const pen = "record" in opening ? (edit.record ?? opening.record) : null;
  const formId = useId();
  const problem = penProblem(insulin, openedOn, days, today);
  const ready = edit.canSave && problem === null;

  return (
    <Sheet
      title={`${t(pen ? "penEditTitle" : "penTitle")} · ${t(`dose_${kind}`)}`}
      onClose={onClose}
      footer={
        <button type="submit" form={formId} className="button button-primary button-big" disabled={!ready}>
          {t("savePen")}
        </button>
      }
    >
      <form
        id={formId}
        className="sheet-form"
        onSubmit={(event) => {
          event.preventDefault();
          if (ready) {
            void edit.save({ saved: onSaved, elsewhere: onElsewhere });
          }
        }}
      >
        <label className="field">
          <span className="field-label">{t("penInsulin")}</span>
          <input
            type="text"
            required
            maxLength={MAX_INSULIN}
            autoComplete="off"
            placeholder={t("penInsulinPlaceholder")}
            value={insulin}
            onChange={(event) => edit.set({ insulin: event.target.value })}
          />
        </label>
        <label className="field">
          <span className="field-label">{t("penOpenedOn")}</span>
          <input type="date" required value={openedOn} max={today} onChange={(event) => edit.set({ openedOn: event.target.value })} />
        </label>
        <label className="field">
          <span className="field-label">{t("penDaysLabel")}</span>
          <input
            type="number"
            required
            inputMode="numeric"
            min={1}
            max={MAX_PEN_DAYS}
            step={1}
            value={days}
            onChange={(event) => edit.set({ days: event.target.value })}
          />
          <span className="muted small">{t("penDaysHint")}</span>
        </label>
        {problem && (insulin !== "" || pen) && (
          <p className="field-problem" role="alert">
            {t(problem, { max: problem === "penInsulinTooLong" ? MAX_INSULIN : MAX_PEN_DAYS })}
          </p>
        )}
        <SheetError text={edit.error} />
        {pen && onDelete && (
          <button type="button" className="button button-quiet danger" disabled={edit.busy || edit.gone} onClick={() => onDelete(pen)}>
            <Icon name="trash" size={20} />
            {t("deletePen")}
          </button>
        )}
      </form>
    </Sheet>
  );
}
