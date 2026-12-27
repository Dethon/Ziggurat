import { useId } from "react";
import { api } from "../api";
import { Icon } from "../components/Icon";
import { Sheet } from "../components/Sheet";
import { SheetError } from "../components/SheetError";
import { MAX_PERIOD_DAYS, periodProblem, refusedBecause, type PeriodProblem } from "../cycle";
import type { After } from "../edit";
import { useEdit } from "../editing";
import { errorMessage } from "../errors";
import { formatDays } from "../format";
import type { Language, Translate } from "../i18n";
import { periodFields, periodRecord } from "../records";
import { useSettings } from "../settings";
import type { Period, SavePeriod } from "../types";

export function problemText(problem: PeriodProblem, t: Translate, language: Language): string {
  return typeof problem === "string"
    ? t(problem, { max: MAX_PERIOD_DAYS })
    : t(problem.key, { start: formatDays(problem.start, problem.start, language) });
}

// A period started or ended on another day than today, or one she recorded opened to change or
// delete. `initial` is the days it opens on: a new one's, or a recorded one's with a day already changed
// in it, as ending the one still going is offered with today as its end.
export function PeriodSheet({
  period,
  initial,
  periods,
  today,
  onClose,
  onSaved,
  onElsewhere,
  onRead,
  onDelete,
}: {
  period?: Period;
  initial: SavePeriod;
  // All her periods, to say before saving that the days clash with one.
  periods: readonly Period[];
  today: string;
  onClose: () => void;
  onSaved: (period: Period) => void;
  onElsewhere: After<Period>["elsewhere"];
  // Her periods read again, to say what a refused one clashes with.
  onRead: (periods: Period[]) => void;
  onDelete?: (period: Period) => void;
}) {
  const { t, language } = useSettings();
  const days = periodFields(initial, today);
  const edit = useEdit(periodRecord(today), period ? { record: period, over: days } : { blank: days, create: api.createPeriod });
  const { start, end, ongoing } = edit.fields;
  const formId = useId();
  const values = { start, end: ongoing ? null : end };
  const others = periods.filter((other) => other.id !== period?.id);
  const problem = start ? periodProblem(start, values.end, today, others) : null;
  const ready = edit.canSave && start !== "" && (ongoing || end !== "") && problem === null;

  // Refused over a period this page had not heard of: said under the days once it has.
  async function said(failure: unknown) {
    const refused = await refusedBecause(values, period?.id, today, api.periods);
    if (refused) {
      onRead(refused.periods);
    }
    return refused?.problem ? null : errorMessage(failure, t, "save");
  }

  return (
    <Sheet
      title={t(period ? "periodEditTitle" : "periodTitle")}
      onClose={onClose}
      footer={
        <button type="submit" form={formId} className="button button-primary button-big" disabled={!ready}>
          {t("savePeriod")}
        </button>
      }
    >
      <form
        id={formId}
        className="sheet-form"
        onSubmit={(event) => {
          event.preventDefault();
          if (ready) {
            void edit.save({ saved: onSaved, elsewhere: onElsewhere, said });
          }
        }}
      >
        <label className="field">
          <span className="field-label">{t("periodStart")}</span>
          <input type="date" required value={start} max={today} onChange={(event) => edit.set({ start: event.target.value })} />
        </label>
        <label className="check">
          <input type="checkbox" checked={ongoing} onChange={(event) => edit.set({ ongoing: event.target.checked })} />
          <span>{t("periodOngoing")}</span>
        </label>
        {!ongoing && (
          <label className="field">
            <span className="field-label">{t("periodEnd")}</span>
            <input
              type="date"
              required
              value={end}
              min={start || undefined}
              max={today}
              onChange={(event) => edit.set({ end: event.target.value })}
            />
          </label>
        )}
        {problem && (
          <p className="field-problem" role="alert">
            {problemText(problem, t, language)}
          </p>
        )}
        <SheetError text={edit.error} />
        {period && onDelete && (
          <button
            type="button"
            className="button button-quiet danger"
            disabled={edit.busy || edit.gone}
            onClick={() => onDelete(edit.record ?? period)}
          >
            <Icon name="trash" size={20} />
            {t("deletePeriod")}
          </button>
        )}
      </form>
    </Sheet>
  );
}
