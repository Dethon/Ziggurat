import { useEffect } from "react";
import { SheetError } from "../../components/SheetError";
import { useEdit } from "../../editing";
import { glucoseErrorMessage, HIGHEST, LOWEST, rangeProblem, retypeRange, shownRange, switchRangeUnit, UNIT_LABEL } from "../../glucose";
import { rangeRecord } from "../../records";
import { useSettings } from "../../settings";
import { useToast } from "../../toast";
import type { GlucoseLink, GlucoseUnit } from "../../types";

const UNITS: GlucoseUnit[] = ["mgdl", "mmol"];

// Her unit and range, typed in her unit and kept in mg/dL. Always open, over a link the tab reads again
// every minute, which it follows. `onChanged` is told once it was saved, or found changed elsewhere.
export function RangeForm({ link, onChanged }: { link: GlucoseLink; onChanged: () => void }) {
  const { t } = useSettings();
  const toast = useToast();
  const { fields: draft, follow, ...edit } = useEdit(rangeRecord, { record: link });
  const { unit } = draft;
  const wrong = rangeProblem(draft.low, draft.high);
  useEffect(() => follow(link), [follow, link]);

  function saved() {
    toast({ text: t("glucoseSettingsSaved") });
    onChanged();
  }

  const step = unit === "mmol" ? 0.1 : 1;
  const bound = (mgPerDl: number) => shownRange(mgPerDl, mgPerDl, unit).low;
  return (
    <form
      className="sheet-form glucose-settings"
      onSubmit={(event) => {
        event.preventDefault();
        if (!wrong) {
          void edit.save({ saved, elsewhere: onChanged, said: (failure) => glucoseErrorMessage(failure, t) });
        }
      }}
    >
      <h3 className="field-label">{t("glucoseSettingsTitle")}</h3>
      <div className="segmented" role="group" aria-label={t("glucoseUnit")}>
        {UNITS.map((option) => (
          <button
            key={option}
            type="button"
            className={unit === option ? "segment segment-on" : "segment"}
            aria-pressed={unit === option}
            onClick={() => edit.set(switchRangeUnit(draft, option))}
          >
            {UNIT_LABEL[option]}
          </button>
        ))}
      </div>
      <fieldset className="glucose-range">
        <legend className="field-label">{t("glucoseTarget")}</legend>
        <label className="field">
          <span className="field-label">{t("glucoseTargetLow")}</span>
          <input
            type="number"
            inputMode="decimal"
            step={step}
            min={bound(LOWEST)}
            max={bound(HIGHEST)}
            value={draft.lowText}
            onChange={(event) => edit.set(retypeRange(draft, "low", event.target.value))}
          />
        </label>
        <label className="field">
          <span className="field-label">{t("glucoseTargetHigh")}</span>
          <input
            type="number"
            inputMode="decimal"
            step={step}
            min={bound(LOWEST)}
            max={bound(HIGHEST)}
            value={draft.highText}
            onChange={(event) => edit.set(retypeRange(draft, "high", event.target.value))}
          />
        </label>
      </fieldset>
      {wrong && (
        <p className="field-problem" role="alert">
          {t("glucoseRangeProblem", { low: bound(LOWEST), high: bound(HIGHEST), unit: UNIT_LABEL[unit] })}
        </p>
      )}
      <SheetError text={edit.error} />
      {edit.changed && (
        <button type="submit" className="button button-primary" disabled={!edit.canSave || wrong}>
          {t("glucoseSaveSettings")}
        </button>
      )}
    </form>
  );
}
