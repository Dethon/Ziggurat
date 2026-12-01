import { OUTCOME_ICON, outcomeState } from "../log";
import { useSettings } from "../settings";
import type { Meal } from "../types";
import { Icon } from "./Icon";

// How her glucose went after a meal, as she noted it.
export function OutcomeBadge({ meal }: { meal: Meal }) {
  const { t } = useSettings();
  const { outcome } = meal;
  const state = outcomeState(meal);
  if (state === "early") {
    return null;
  }
  if (state === "waiting") {
    // Asked for in its card at the top of the Log; here it only says so.
    return <span className="outcome outcome-unknown">{t("outcomeWaiting")}</span>;
  }
  return (
    <span className={`outcome outcome-${outcome}`}>
      {outcome !== "unknown" && <Icon name={OUTCOME_ICON[outcome]} size={16} />}
      {t(`outcome_${outcome}`)}
    </span>
  );
}
