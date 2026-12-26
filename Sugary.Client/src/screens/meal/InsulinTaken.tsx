import { Icon } from "../../components/Icon";
import { UnitsControl } from "../../components/UnitsControl";
import { MAX_UNITS, type UnitsProblem } from "../../dose";
import { useSettings } from "../../settings";

// The rapid insulin she took for this meal, only ever what she typed; `problem` is why it cannot be a dose.
export function InsulinTaken({
  text,
  problem,
  onChange,
}: {
  text: string;
  problem: UnitsProblem | null;
  onChange: (text: string) => void;
}) {
  const { t } = useSettings();
  return (
    <section className="card insulin-taken" aria-labelledby="insulin-title">
      <div className="field">
        <label id="insulin-title" className="field-label" htmlFor="insulin-units">
          <Icon name="bolt" size={18} />
          {t("insulinTaken")}
        </label>
        <UnitsControl
          id="insulin-units"
          text={text}
          invalid={problem !== null}
          describedBy="insulin-hint"
          onChange={onChange}
        />
        {problem !== null ? (
          <span className="field-problem" role="alert">
            {t(problem, { max: MAX_UNITS })}
          </span>
        ) : (
          <span id="insulin-hint" className="muted small">
            {t("insulinTakenHint")}
          </span>
        )}
      </div>
    </section>
  );
}
