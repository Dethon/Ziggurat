import { useEffect, useId, useState } from "react";
import { api } from "../api";
import { bloodBounds, inFuture, MAX_NOTE, readBlood } from "../blood";
import { Icon } from "../components/Icon";
import { Sheet } from "../components/Sheet";
import { SheetError } from "../components/SheetError";
import type { After } from "../edit";
import { useEdit } from "../editing";
import { toLocalInput } from "../format";
import { UNIT_LABEL } from "../glucose";
import { bloodRecord } from "../records";
import { useSettings } from "../settings";
import type { BloodReading, GlucoseUnit } from "../types";

// A finger-prick she took, or one she recorded opened to change or delete. Its value is typed in her
// unit, and so the field waits for it: 22 is a plausible reading in both, so it is never typed on a
// guessed one. A new reading starts empty, never at the sensor's value, and now; both can be changed.
export function BloodSheet({
  reading,
  unit: known,
  onClose,
  onSaved,
  onElsewhere,
  onDelete,
}: {
  reading?: BloodReading;
  // Her unit when the screen already knows it; else the sheet reads it.
  unit?: GlucoseUnit;
  onClose: () => void;
  onSaved: (reading: BloodReading) => void;
  onElsewhere: After<BloodReading>["elsewhere"];
  onDelete?: (reading: BloodReading) => void;
}) {
  const { t } = useSettings();
  const [unit, setUnit] = useState<GlucoseUnit | "unreadable" | null>(known ?? null);
  const formId = useId();
  const [ready, setReady] = useState(false);

  useEffect(() => {
    if (known) {
      return;
    }
    let current = true;
    api.glucoseNow().then(
      (now) => current && setUnit(now.unit),
      () => current && setUnit("unreadable"),
    );
    return () => {
      current = false;
    };
  }, [known]);

  return (
    <Sheet
      title={t(reading ? "bloodEditTitle" : "bloodTitle")}
      onClose={onClose}
      footer={
        <button type="submit" form={formId} className="button button-primary button-big" disabled={!ready}>
          {t("bloodSave")}
        </button>
      }
    >
      {unit === "unreadable" ? (
        <p className="notice notice-error" role="alert">
          <Icon name="alert" size={18} /> <span>{t("bloodUnitUnreadable")}</span>
        </p>
      ) : (
        unit && (
          <BloodForm
            formId={formId}
            reading={reading}
            unit={unit}
            onReady={setReady}
            onSaved={onSaved}
            onElsewhere={onElsewhere}
            onDelete={onDelete}
          />
        )
      )}
    </Sheet>
  );
}

function BloodForm({
  formId,
  reading,
  unit,
  onReady,
  onSaved,
  onElsewhere,
  onDelete,
}: {
  formId: string;
  reading?: BloodReading;
  unit: GlucoseUnit;
  onReady: (ready: boolean) => void;
  onSaved: (reading: BloodReading) => void;
  onElsewhere: After<BloodReading>["elsewhere"];
  onDelete?: (reading: BloodReading) => void;
}) {
  const { t } = useSettings();
  const edit = useEdit(
    bloodRecord(unit),
    reading
      ? { record: reading }
      : { blank: { value: "", when: toLocalInput(new Date().toISOString()), note: "" }, create: api.createBloodReading },
  );
  const { value, when, note } = edit.fields;
  const valueId = useId();
  const read = readBlood(value, unit);
  // Said once she has typed something, not while the field is still empty.
  const problem = typeof read === "string" && value.trim() !== "" ? t(read, bloodBounds(unit)) : null;
  const later = !!when && inFuture(new Date(when).toISOString());
  const ready = edit.canSave && typeof read === "number" && !!when && !later;

  useEffect(() => onReady(ready), [ready, onReady]);

  return (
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
      <p className="muted small">{t("bloodHint")}</p>
      <div className="field">
        <label className="field-label" htmlFor={valueId}>
          {t("bloodValue", { unit: UNIT_LABEL[unit] })}
        </label>
        <input
          id={valueId}
          inputMode="decimal"
          autoComplete="off"
          value={value}
          aria-invalid={problem !== null}
          onChange={(event) => edit.set({ value: event.target.value })}
        />
        {problem && (
          <span className="field-problem" role="alert">
            {problem}
          </span>
        )}
      </div>
      <label className="field">
        <span className="field-label">{t("when")}</span>
        <input
          type="datetime-local"
          required
          value={when}
          aria-invalid={later}
          onChange={(event) => edit.set({ when: event.target.value })}
        />
        {later && (
          <span className="field-problem" role="alert">
            {t("bloodInFuture")}
          </span>
        )}
      </label>
      <label className="field">
        <span className="field-label">{t("bloodNote")}</span>
        <input
          value={note}
          maxLength={MAX_NOTE}
          placeholder={t("bloodNotePlaceholder")}
          onChange={(event) => edit.set({ note: event.target.value })}
        />
      </label>
      <SheetError text={edit.error} />
      {reading && onDelete && (
        <button
          type="button"
          className="button button-quiet danger"
          disabled={edit.busy || edit.gone}
          onClick={() => onDelete(edit.record ?? reading)}
        >
          <Icon name="trash" size={20} />
          {t("bloodDelete")}
        </button>
      )}
    </form>
  );
}
