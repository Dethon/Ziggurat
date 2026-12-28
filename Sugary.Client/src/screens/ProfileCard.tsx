import { useCallback, useEffect, useId, useState } from "react";
import { api } from "../api";
import { useMinute, useReturn } from "../clock";
import { useConfirm } from "../components/Confirm";
import { Icon } from "../components/Icon";
import { localDay } from "../cycle";
import { askNow, changeNow } from "../edit";
import { errorMessage } from "../errors";
import { formatDays, formatUnits } from "../format";
import { MeasurementChart } from "../components/MeasurementChart";
import { charted, DIABETES_TYPES, fittingRange, history, latest, MEASUREMENT_KINDS, SEXES, UNIT, type HistoryRange } from "../profile";
import { profileRecord } from "../records";
import { useSettings } from "../settings";
import { openReads } from "../reads";
import { useToast } from "../toast";
import { useTries } from "../trying";
import type { DiabetesType, Measurement, MeasurementKind, Profile } from "../types";
import { MeasurementHistorySheet } from "./MeasurementHistorySheet";
import { MeasurementSheet } from "./MeasurementSheet";

const ICON = { height: "ruler", weight: "scale" } as const;

// Who she is: her sex (the Cycle tab follows it), her diabetes and when it was diagnosed, each saved as
// she changes it; and her height and weight as a history of days. The agent reads all of it beside
// her log; nothing she leaves empty is filled in for her.
export function ProfileCard({
  profile,
  onChange,
  readOnly = false,
}: {
  // Null while it could not be read, which is not to say it was never filled in.
  profile: Profile | null;
  onChange: (profile: Profile) => void;
  // Somebody else's profile: shown, every field and entry closed to change.
  readOnly?: boolean;
}) {
  const { t, language } = useSettings();
  const toast = useToast();
  const [confirm, confirming] = useConfirm();
  const id = useId();
  const today = localDay(new Date(useMinute()));
  const thisYear = today.slice(0, 4);
  const [measurements, setMeasurements] = useState<Measurement[] | null>(null);
  const { error, ask, say, unread } = useTries();
  const [sheet, setSheet] = useState<{ kind: MeasurementKind; measurement?: Measurement } | null>(null);
  // A kind's history screen, kept open under an entry opened from it, so closing the entry returns there.
  const [viewing, setViewing] = useState<{ kind: MeasurementKind; range: HistoryRange } | null>(null);

  const [reads] = useState(openReads);

  const load = useCallback(
    () =>
      reads.read(
        api.measurements,
        (measurements) => {
          setMeasurements(measurements);
          unread(null);
        },
        (failure) => unread(errorMessage(failure, t)),
      ),
    [t, unread, reads],
  );

  useEffect(() => {
    void load();
  }, [load]);
  useReturn(load);

  // A history emptied by its last delete closes, rather than waiting to reopen on the next add.
  useEffect(() => {
    if (viewing && measurements && history(measurements, viewing.kind).length === 0) {
      setViewing(null);
    }
  }, [viewing, measurements]);

  async function save(profile: Profile, change: Partial<Profile>) {
    await ask(() =>
      changeNow(profileRecord, profile, change, t, {
        saved: (saved) => {
          onChange(saved);
          toast({ text: t("profileSaved") });
        },
        elsewhere: (now) => now && onChange(now),
        reread: load,
      }),
    );
  }

  async function remove(measurement: Measurement) {
    if (!(await confirm({ title: t("measurementDeleteTitle"), body: t("measurementDeleteBody"), confirm: t("deleteMeasurement") }))) {
      return;
    }
    setSheet(null);
    await ask(() => askNow(api.deleteMeasurement(measurement.id), t, { saved: () => void load() }));
  }

  const day = (value: string) => formatDays(value, value, language, thisYear);
  const shownValue = (m: Measurement) => `${formatUnits(m.value, language)} ${UNIT[m.kind]}`;

  return (
    <section className="card setting" aria-labelledby={`${id}-title`}>
      <div>
        <h2 id={`${id}-title`}>{t("profileTitle")}</h2>
        <p className="muted small">{t("profileHint")}</p>
      </div>
      {error && (
        <p className="notice notice-error" role="alert">
          <Icon name="alert" size={18} /> <span>{error}</span>
        </p>
      )}

      {profile ? (
        <ProfileFields id={id} profile={profile} today={today} readOnly={readOnly} onSave={(change) => void save(profile, change)} />
      ) : (
        <p className="notice" role="status">
          <Icon name="info" size={18} /> <span>{t("profileUnread")}</span>
        </p>
      )}

      {measurements && (
        <div className="rows">
          {MEASUREMENT_KINDS.map((kind) => {
            const current = latest(measurements, kind);
            const past = history(measurements, kind);
            return (
              <div key={kind} className="measurement-kind">
                {readOnly ? (
                  <div className="row-link row-static period-row measurement-row">
                    <Icon name={ICON[kind]} size={20} />
                    <span className="period-row-text">
                      <span className="item-name">{t(`measure_${kind}`)}</span>
                      <span className="item-meta">
                        {current ? `${shownValue(current)} · ${t("measurementSince", { date: day(current.on) })}` : t("measurementNone")}
                      </span>
                    </span>
                  </div>
                ) : (
                  <button
                    type="button"
                    className="row-link period-row measurement-row"
                    aria-haspopup="dialog"
                    aria-label={t(`measurementAdd_${kind}`)}
                    onClick={() => setSheet({ kind })}
                  >
                    <Icon name={ICON[kind]} size={20} />
                    <span className="period-row-text">
                      <span className="item-name">{t(`measure_${kind}`)}</span>
                      <span className="item-meta">
                        {current ? `${shownValue(current)} · ${t("measurementSince", { date: day(current.on) })}` : t("measurementNone")}
                      </span>
                    </span>
                    <Icon name="plus" size={20} />
                  </button>
                )}
                {past.length > 0 && (
                  <button
                    type="button"
                    className="measurement-history-link"
                    aria-haspopup="dialog"
                    aria-label={`${t(`measurementHistoryTitle_${kind}`)} (${past.length})`}
                    onClick={() => setViewing({ kind, range: fittingRange(past, today) })}
                  >
                    {charted(past) && <MeasurementChart kind={kind} measurements={past} today={today} />}
                    <span className="measurement-history-label">
                      {t("measurementHistory", { n: past.length })}
                      <Icon name="chevronRight" size={18} />
                    </span>
                  </button>
                )}
              </div>
            );
          })}
        </div>
      )}
      {!readOnly && <p className="muted small">{t("measurementsHint")}</p>}
      {viewing && !sheet && measurements && (
        <MeasurementHistorySheet
          kind={viewing.kind}
          past={history(measurements, viewing.kind)}
          range={viewing.range}
          today={today}
          onRange={(range) => setViewing({ ...viewing, range })}
          onOpen={readOnly ? undefined : (measurement) => setSheet({ kind: viewing.kind, measurement })}
          onAdd={readOnly ? undefined : () => setSheet({ kind: viewing.kind })}
          onClose={() => setViewing(null)}
        />
      )}
      {sheet && !readOnly && (
        <MeasurementSheet
          kind={sheet.kind}
          measurement={sheet.measurement}
          others={measurements ?? []}
          today={today}
          onClose={() => setSheet(null)}
          onSaved={() => {
            setSheet(null);
            say(null);
            toast({ text: t("measurementSaved") });
            void load();
          }}
          behind={{ elsewhere: () => void load(), reread: load }}
          onDelete={(m) => void remove(m)}
        />
      )}
      {confirming}
    </section>
  );
}

function ProfileFields({
  id,
  profile,
  today,
  readOnly,
  onSave,
}: {
  id: string;
  profile: Profile;
  today: string;
  readOnly: boolean;
  onSave: (change: Partial<Profile>) => void;
}) {
  const { t } = useSettings();
  return (
    <>
      <div className="field">
        <span className="field-label" id={`${id}-sex`}>
          {t("sex")}
        </span>
        <div className="segmented" role="group" aria-labelledby={`${id}-sex`}>
          {SEXES.map((sex) => (
            <button
              key={sex}
              type="button"
              className={profile.sex === sex ? "segment segment-on" : "segment"}
              aria-pressed={profile.sex === sex}
              disabled={readOnly}
              onClick={() => onSave({ sex: profile.sex === sex ? null : sex })}
            >
              {t(`sex_${sex}`)}
            </button>
          ))}
        </div>
        <span className="muted small">{t("sexHint")}</span>
      </div>

      <label className="field" htmlFor={`${id}-type`}>
        <span className="field-label">{t("diabetesType")}</span>
        <select
          id={`${id}-type`}
          value={profile.diabetesType ?? ""}
          disabled={readOnly}
          onChange={(event) => onSave({ diabetesType: (event.target.value || null) as DiabetesType | null })}
        >
          <option value="">{t("diabetesTypeUnsaid")}</option>
          {DIABETES_TYPES.map((type) => (
            <option key={type} value={type}>
              {t(`diabetes_${type}`)}
            </option>
          ))}
        </select>
      </label>

      <DayField
        label={t("bornOn")}
        saved={profile.bornOn}
        min="1900-01-01"
        max={today}
        readOnly={readOnly}
        onSave={(bornOn) => onSave({ bornOn })}
      />
      <DayField
        label={t("diagnosedOn")}
        saved={profile.diagnosedOn}
        min={profile.bornOn ?? "1900-01-01"}
        max={today}
        readOnly={readOnly}
        onSave={(diagnosedOn) => onSave({ diagnosedOn })}
      />
    </>
  );
}

// A day of hers, saved when she leaves the field: a typed year passes through 0002 and 0020 on its way
// to 2015, and each save of those would race the next. Emptied, it is taken back.
function DayField({
  label,
  saved,
  min,
  max,
  readOnly,
  onSave,
}: {
  label: string;
  saved: string | null;
  min: string;
  max: string;
  readOnly: boolean;
  onSave: (day: string | null) => void;
}) {
  const id = useId();
  const [typed, setTyped] = useState(saved ?? "");
  useEffect(() => setTyped(saved ?? ""), [saved]);
  return (
    <label className="field" htmlFor={id}>
      <span className="field-label">{label}</span>
      <input
        id={id}
        type="date"
        min={min}
        max={max}
        readOnly={readOnly}
        value={typed}
        onChange={(event) => setTyped(event.target.value)}
        onBlur={() => {
          if (readOnly) {
            return;
          }
          const day = typed || null;
          if (day !== saved && (day === null || (day >= min && day <= max))) {
            onSave(day);
          }
        }}
      />
    </label>
  );
}
