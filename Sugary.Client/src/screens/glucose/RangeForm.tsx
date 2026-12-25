import { useState } from "react";
import { api } from "../../api";
import { Icon } from "../../components/Icon";
import { glucoseErrorMessage, HIGHEST, LOWEST, rangeDraft, rangeProblem, retypeRange, shownRange, switchRangeUnit, UNIT_LABEL } from "../../glucose";
import { useSettings } from "../../settings";
import { overRecord, useShown } from "../../stale";
import { useToast } from "../../toast";
import type { GlucoseLink, GlucoseSettings, GlucoseUnit } from "../../types";

const UNITS: GlucoseUnit[] = ["mgdl", "mmol"];

// Her unit and range, typed in her unit and kept in mg/dL. A field she did not touch goes back as
// recorded (overRecord), so a range shown in mmol/L and rounded is never taken for her change.
export function RangeForm({ link, onSaved }: { link: GlucoseLink; onSaved: () => void }) {
  const { t } = useSettings();
  const toast = useToast();
  const recorded: GlucoseSettings = { unit: link.unit, targetLow: link.targetLow, targetHigh: link.targetHigh };
  const [draft, setDraft] = useState(() => rangeDraft(link.targetLow, link.targetHigh, link.unit));
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const { unit } = draft;
  const values: GlucoseSettings = { unit, targetLow: draft.low, targetHigh: draft.high };
  const shown = useShown(values);
  const changed = JSON.stringify(values) !== JSON.stringify(shown);
  const wrong = rangeProblem(values.targetLow, values.targetHigh);

  async function save() {
    setBusy(true);
    setError(null);
    try {
      await api.saveGlucoseSettings(overRecord(recorded, shown, values), recorded);
      toast({ text: t("glucoseSettingsSaved") });
      onSaved();
    } catch (failure) {
      setError(glucoseErrorMessage(failure, t));
      setBusy(false);
    }
  }

  const step = unit === "mmol" ? 0.1 : 1;
  const bound = (mgPerDl: number) => shownRange(mgPerDl, mgPerDl, unit).low;
  return (
    <form
      className="sheet-form glucose-settings"
      onSubmit={(event) => {
        event.preventDefault();
        void save();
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
            onClick={() => setDraft(switchRangeUnit(draft, option))}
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
            onChange={(event) => setDraft(retypeRange(draft, "low", event.target.value))}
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
            onChange={(event) => setDraft(retypeRange(draft, "high", event.target.value))}
          />
        </label>
      </fieldset>
      {wrong && (
        <p className="field-problem" role="alert">
          {t("glucoseRangeProblem", { low: bound(LOWEST), high: bound(HIGHEST), unit: UNIT_LABEL[unit] })}
        </p>
      )}
      {error && (
        <p className="notice notice-error" role="alert">
          <Icon name="alert" size={18} /> <span>{error}</span>
        </p>
      )}
      {changed && (
        <button type="submit" className="button button-primary" disabled={busy || wrong}>
          {t("glucoseSaveSettings")}
        </button>
      )}
    </form>
  );
}
