import { useId } from "react";
import { api } from "../api";
import { Icon } from "../components/Icon";
import { Sheet } from "../components/Sheet";
import { SheetError } from "../components/SheetError";
import type { Behind } from "../edit";
import { useEdit } from "../editing";
import { formatDays } from "../format";
import { BOUNDS, dayTaken, measurementProblem } from "../profile";
import { measurementRecord } from "../records";
import { useSettings } from "../settings";
import type { Measurement, MeasurementKind } from "../types";

// A height or a weight: a new one, or one opened to correct or delete. The kind stays: a weight is
// never corrected into a height.
export function MeasurementSheet({
  measurement,
  kind,
  others,
  today,
  onClose,
  onSaved,
  behind,
  onDelete,
}: {
  measurement?: Measurement;
  kind: MeasurementKind;
  others: readonly Measurement[];
  today: string;
  onClose: () => void;
  onSaved: () => void;
  behind: Behind<Measurement>;
  onDelete?: (measurement: Measurement) => void;
}) {
  const { t, language } = useSettings();
  const edit = useEdit(
    measurementRecord(language),
    measurement ? { record: measurement } : { blank: { kind, on: today, value: "" }, create: api.createMeasurement },
  );
  const { on, value } = edit.fields;
  const formId = useId();
  const problem =
    measurementProblem(kind, value, on, today) ?? (dayTaken(others, kind, on, measurement?.id) ? "measurementDayTaken" : null);
  const ready = edit.canSave && problem === null;

  return (
    <Sheet
      title={t(measurement ? `measurementEdit_${kind}` : `measurementAdd_${kind}`)}
      onClose={onClose}
      footer={
        <button type="submit" form={formId} className="button button-primary button-big" disabled={!ready}>
          {t("saveMeasurement")}
        </button>
      }
    >
      <form
        id={formId}
        className="sheet-form"
        onSubmit={(event) => {
          event.preventDefault();
          if (ready) {
            void edit.save({ ...behind, saved: onSaved });
          }
        }}
      >
        <label className="field">
          <span className="field-label">{t(`measurementValue_${kind}`)}</span>
          <input
            type="text"
            required
            inputMode="decimal"
            autoComplete="off"
            value={value}
            onChange={(event) => edit.set({ value: event.target.value })}
          />
        </label>
        <label className="field">
          <span className="field-label">{t("measurementOn")}</span>
          <input type="date" required value={on} max={today} onChange={(event) => edit.set({ on: event.target.value })} />
        </label>
        {problem && (value !== "" || measurement) && (
          <p className="field-problem" role="alert">
            {t(problem, { ...BOUNDS[kind], on: formatDays(on, on, language, today.slice(0, 4)) })}
          </p>
        )}
        {/* The list read again shows the day taken, which is then said above. */}
        <SheetError text={problem ? null : edit.error} />
        {measurement && onDelete && (
          <button
            type="button"
            className="button button-quiet danger"
            disabled={edit.busy || edit.gone}
            onClick={() => onDelete(edit.record ?? measurement)}
          >
            <Icon name="trash" size={20} />
            {t("deleteMeasurement")}
          </button>
        )}
      </form>
    </Sheet>
  );
}
