import { useId } from "react";
import { Icon } from "../components/Icon";
import { Sheet } from "../components/Sheet";
import { SheetError } from "../components/SheetError";
import { dayAction, dayDate } from "../cycle";
import { FLOWS, nothingSaid, SYMPTOMS, toggled } from "../days";
import type { Behind } from "../edit";
import { useEdit } from "../editing";
import { formatDay, formatDays } from "../format";
import { sentence } from "../meal";
import { dayRecord } from "../records";
import { useSettings } from "../settings";
import { useTries } from "../trying";
import type { DayNote, Flow, Period, SavePeriod } from "../types";

export const MAX_DAY_NOTE = 500;

// How many drops a flow is drawn with: spotting one small one, heavy three.
const DROPS: Record<Flow, number> = { spotting: 1, light: 1, medium: 2, heavy: 3 };

// Everything about one day: her flow, her symptoms, her words, and the period action that applies to
// it. `readOnly` is a day of somebody else's cycle: what was said is read, and nothing is offered to
// change.
export function DaySheet({
  note,
  readOnly = false,
  periods,
  today,
  onClose,
  onSaved,
  behind,
  onPeriod,
  onOpenPeriod,
}: {
  // What is said of the day; an empty one (emptyDay) where nothing is.
  note: DayNote;
  readOnly?: boolean;
  periods: readonly Period[];
  today: string;
  onClose: () => void;
  // The day as it was saved; closing is the sheet's own (onClose), which may go on to the day's period.
  onSaved: (note: DayNote) => void;
  behind: Behind<DayNote>;
  // Save these days at once (start on this day, or end the ongoing period on it): what to say of it, or
  // null once saved.
  onPeriod: (values: SavePeriod, period?: Period) => Promise<string | null>;
  // Open the period sheet: the one this day belongs to, or a new one starting on it.
  onOpenPeriod: (period: Period | undefined, initial: SavePeriod) => void;
}) {
  const { t, language } = useSettings();
  const { day } = note;
  const edit = useEdit(dayRecord, { record: note });
  const entry = edit.fields;
  // Its period started or ended on this day, with one tap.
  const period = useTries();
  const formId = useId();
  const action = dayAction(day, periods, today);

  // Saved, or left for its period, the day closes this sheet, so what was typed of it is saved first; refused,
  // she stays here and is told why.
  function leaving(go: () => void) {
    if (!edit.changed) {
      go();
      return;
    }
    void edit.save({
      ...behind,
      saved: (kept) => {
        onSaved(kept);
        go();
      },
    });
  }

  if (readOnly) {
    return (
      <Sheet title={sentence(formatDay(dayDate(day), language))} onClose={onClose}>
        <div className="sheet-form">
          {nothingSaid(note) ? (
            <p className="day-note-read">{t("dayNoNote")}</p>
          ) : (
            <>
              {note.flow && (
                <p>
                  <span className="field-label">{t("dayFlow")}</span>
                  <br />
                  {t(`flow_${note.flow}`)}
                </p>
              )}
              {note.symptoms.length > 0 && (
                <p>
                  <span className="field-label">{t("daySymptoms")}</span>
                  <br />
                  {note.symptoms.map((symptom) => t(`symptom_${symptom}`)).join(", ")}
                </p>
              )}
              {note.text.trim() && (
                <p>
                  <span className="field-label">{t("dayNote")}</span>
                  <br />
                  <span className="day-note-read">{note.text.trim()}</span>
                </p>
              )}
            </>
          )}
        </div>
      </Sheet>
    );
  }

  return (
    <Sheet
      title={sentence(formatDay(dayDate(day), language))}
      onClose={onClose}
      footer={
        <button
          type="submit"
          form={formId}
          className="button button-primary button-big"
          disabled={!edit.canSave}
        >
          {t("saveDay")}
        </button>
      }
    >
      <form
        id={formId}
        className="sheet-form"
        onSubmit={(event) => {
          event.preventDefault();
          leaving(onClose);
        }}
      >
        {action.kind === "open" ? (
          <button
            type="button"
            className="row-button period-in-day"
            onClick={() => leaving(() => onOpenPeriod(action.period, { start: action.period.start, end: action.period.end }))}
          >
            <Icon name="drop" size={20} />
            <span>
              {t("periodOfDays", {
                days:
                  action.period.end === null
                    ? t("periodSince", { date: formatDays(action.period.start, action.period.start, language) })
                    : formatDays(action.period.start, action.period.end, language),
              })}
            </span>
            <Icon name="chevronRight" size={20} />
          </button>
        ) : (
          <button
            type="button"
            className="button button-secondary"
            disabled={edit.busy || period.busy}
            onClick={() =>
              leaving(() => {
                if (action.kind === "end") {
                  void period.tap(() => onPeriod({ start: action.period.start, end: day }, action.period));
                } else if (action.ongoing) {
                  void period.tap(() => onPeriod({ start: day, end: null }));
                } else {
                  onOpenPeriod(undefined, { start: day, end: day });
                }
              })
            }
          >
            <Icon name="drop" size={20} />
            {t(action.kind === "end" ? "periodEndThisDay" : "periodStartThisDay")}
          </button>
        )}
        {/* One flow at most: a tap on the one chosen takes it back. */}
        <div className="field">
          <span className="field-label" id={`${formId}-flow`}>
            {t("dayFlow")}
          </span>
          <div className="chips day-flows" role="group" aria-labelledby={`${formId}-flow`}>
            {FLOWS.map((flow) => (
              <button
                key={flow}
                type="button"
                className={entry.flow === flow ? "chip chip-on day-flow" : "chip day-flow"}
                aria-pressed={entry.flow === flow}
                onClick={() => edit.set({ flow: entry.flow === flow ? null : flow })}
              >
                <span className={`day-flow-drops day-flow-${flow}`} aria-hidden="true">
                  {Array.from({ length: DROPS[flow] }, (_, n) => (
                    <Icon key={n} name="drop" size={flow === "spotting" ? 12 : 16} />
                  ))}
                </span>
                {t(`flow_${flow}`)}
              </button>
            ))}
          </div>
        </div>
        <div className="field">
          <span className="field-label" id={`${formId}-symptoms`}>
            {t("daySymptoms")}
          </span>
          <div className="chips" role="group" aria-labelledby={`${formId}-symptoms`}>
            {SYMPTOMS.map((symptom) => (
              <button
                key={symptom}
                type="button"
                className={entry.symptoms.includes(symptom) ? "chip chip-on" : "chip"}
                aria-pressed={entry.symptoms.includes(symptom)}
                onClick={() => edit.set({ symptoms: toggled(entry.symptoms, symptom) })}
              >
                {t(`symptom_${symptom}`)}
              </button>
            ))}
          </div>
        </div>
        <label className="field">
          <span className="field-label">{t("dayNote")}</span>
          <textarea
            rows={3}
            value={entry.text}
            maxLength={MAX_DAY_NOTE}
            placeholder={t("dayNotePlaceholder")}
            onChange={(event) => edit.set({ text: event.target.value })}
          />
        </label>
        <SheetError text={edit.error ?? period.error} />
      </form>
    </Sheet>
  );
}
