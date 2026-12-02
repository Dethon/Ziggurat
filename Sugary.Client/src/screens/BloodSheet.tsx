import { useEffect, useId, useState } from "react";
import { api } from "../api";
import { bloodBounds, inFuture, MAX_NOTE, readBlood, restoredReading, typedBlood } from "../blood";
import { Icon } from "../components/Icon";
import { Sheet } from "../components/Sheet";
import { useEdited } from "../edited";
import { errorMessage } from "../errors";
import { toLocalInput } from "../format";
import { UNIT_LABEL } from "../glucose";
import { overRecord, useShown } from "../stale";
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
  onDelete,
}: {
  reading?: BloodReading;
  // Her unit when the screen already knows it; else the sheet reads it.
  unit?: GlucoseUnit;
  onClose: () => void;
  onSaved: (reading: BloodReading) => void;
  onDelete?: (reading: BloodReading) => void;
}) {
  const { t } = useSettings();
  const [unit, setUnit] = useState<GlucoseUnit | "unreadable" | null>(known ?? null);
  const formId = useId();
  const [ready, setReady] = useState(false);
  const [busy, setBusy] = useState(false);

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
        <button type="submit" form={formId} className="button button-primary button-big" disabled={busy || !ready}>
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
            busy={busy}
            onBusy={setBusy}
            onReady={setReady}
            onSaved={onSaved}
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
  busy,
  onBusy,
  onReady,
  onSaved,
  onDelete,
}: {
  formId: string;
  reading?: BloodReading;
  unit: GlucoseUnit;
  busy: boolean;
  onBusy: (busy: boolean) => void;
  onReady: (ready: boolean) => void;
  onSaved: (reading: BloodReading) => void;
  onDelete?: (reading: BloodReading) => void;
}) {
  const { t } = useSettings();
  const [value, setValue] = useState(() => (reading ? typedBlood(reading.mgPerDl, unit) : ""));
  const [when, setWhen] = useState(() => toLocalInput(reading?.measuredAt ?? new Date().toISOString()));
  const [note, setNote] = useState(reading?.note ?? "");
  const [error, setError] = useState<string | null>(null);
  const valueId = useId();
  const read = readBlood(value, unit);
  // Said once she has typed something, not while the field is still empty.
  const problem = typeof read === "string" && value.trim() !== "" ? t(read, bloodBounds(unit)) : null;
  const values = {
    mgPerDl: typeof read === "number" ? read : null,
    measuredAt: when ? new Date(when).toISOString() : null,
    note: note.trim() || null,
  };
  // A recorded reading is saved again only once something about it changed.
  const edited = useEdited(values);
  const shown = useShown(values);
  const later = !!when && inFuture(new Date(when).toISOString());
  const ready = typeof read === "number" && !!when && !later && (!reading || edited);

  useEffect(() => onReady(ready), [ready, onReady]);

  async function save() {
    if (!ready || typeof read !== "number" || !when) {
      return;
    }
    onBusy(true);
    setError(null);
    const saving = { ...values, mgPerDl: read, measuredAt: new Date(when).toISOString() };
    try {
      onSaved(
        await (reading
          ? api.updateBloodReading(
              reading.id,
              overRecord(restoredReading(reading), shown as typeof saving, saving),
              restoredReading(reading),
            )
          : api.createBloodReading(saving)),
      );
    } catch (failure) {
      setError(errorMessage(failure, t, "save"));
      onBusy(false);
    }
  }

  return (
    <form
      id={formId}
      className="sheet-form"
      onSubmit={(event) => {
        event.preventDefault();
        void save();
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
          onChange={(event) => setValue(event.target.value)}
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
          onChange={(event) => setWhen(event.target.value)}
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
          onChange={(event) => setNote(event.target.value)}
        />
      </label>
      {error && (
        <p className="notice notice-error" role="alert">
          <Icon name="alert" size={18} /> <span>{error}</span>
        </p>
      )}
      {reading && onDelete && (
        <button type="button" className="button button-quiet danger" disabled={busy} onClick={() => onDelete(reading)}>
          <Icon name="trash" size={20} />
          {t("bloodDelete")}
        </button>
      )}
    </form>
  );
}
