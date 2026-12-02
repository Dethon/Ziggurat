import { formatGrams, isRange, shownTotal } from "../carbs";
import { sessionName } from "../exercise";
import { formatDate, formatTime } from "../format";
import type { Entry } from "../log";
import { mealNames } from "../meal";
import { useSettings } from "../settings";
import type { GlucoseUnit } from "../types";
import { Fold } from "./Fold";
import { Icon } from "./Icon";
import { MarkKey, markAmount, markKind } from "./LoggedMarks";
import { OutcomeBadge } from "./OutcomeBadge";

// Everything she logged in the curve's period, newest first: every amount the chart draws, said in
// words, and what was eaten. Folded on every visit, and only read: what she logged is changed in the
// Log. `entries` is null while there is no log of this period to show; the card stays, so one she
// opened stays open as she changes the period.
export function LoggedList({
  entries,
  now,
  unit,
  unreadable,
}: {
  entries: readonly Entry[] | null;
  now: number;
  unit: GlucoseUnit;
  unreadable: boolean;
}) {
  const { t } = useSettings();
  const count = (type: Entry["type"]) => entries?.filter((entry) => entry.type === type).length ?? 0;
  // Blood readings are counted only where there are some: most periods have none.
  const gist = (logged: string, blood: number) => (blood > 0 ? t("curveLogGistBlood", { gist: logged, n: blood }) : logged);
  return (
    <Fold
      id="glucose-log"
      className="logged-card"
      title={t("curveLogTitle")}
      start="folded"
      gist={
        entries && entries.length > 0
          ? gist(t("curveLogGist", { meals: count("meal"), doses: count("dose"), sessions: count("exercise") }), count("blood"))
          : undefined
      }
      lede={
        unreadable ? (
          <span className="logged-unreadable" role="status">
            <Icon name="alert" size={16} /> {t("curveLogUnreadable")}
          </span>
        ) : (
          entries === null && <span className="fold-gist">{t("curveLogReading")}</span>
        )
      }
    >
      {entries?.length === 0 && <p className="muted small">{t("curveLogEmpty")}</p>}
      {entries && entries.length > 0 && (
        // A scroll of its own, reached by the keyboard too, so a long period never buries what follows.
        <ul className="logged-list" tabIndex={0} aria-label={t("curveLogTitle")}>
          {entries.map((entry) => (
            <Row key={entry.id} entry={entry} now={now} unit={unit} />
          ))}
        </ul>
      )}
    </Fold>
  );
}

function Row({ entry, now, unit }: { entry: Entry; now: number; unit: GlucoseUnit }) {
  const { t, language } = useSettings();
  const iso = new Date(entry.at).toISOString();
  const kind = markKind(entry);
  return (
    <li className="logged-row">
      <time className="logged-when" dateTime={iso}>
        <strong>{formatTime(iso, language)}</strong>
        <span>{formatDate(new Date(entry.at), language)}</span>
      </time>
      <div className="logged-what">
        <span className="logged-chips">
          <span className="logged-chip">
            <MarkKey kind={kind} />
            <strong>{entry.type === "exercise" ? sessionName(entry.session, t) : markAmount(entry, now, t, language, unit)}</strong>
            {entry.type === "dose" && t(`dose_${entry.dose.kind}`)}
            {entry.type === "blood" && t("bloodShort")}
          </span>
          {entry.type === "meal" && <MealChips entry={entry} />}
          {entry.type === "exercise" && <span>{markAmount(entry, now, t, language, unit)}</span>}
        </span>
        <Detail entry={entry} />
      </div>
    </li>
  );
}

function MealChips({ entry }: { entry: Extract<Entry, { type: "meal" }> }) {
  const carbs = shownTotal(entry.meal.items);
  return (
    <>
      {isRange(carbs) && (
        <span>
          {formatGrams(carbs.low)}–{formatGrams(carbs.high)}&nbsp;g
        </span>
      )}
      <OutcomeBadge meal={entry.meal} />
    </>
  );
}

function Detail({ entry }: { entry: Entry }) {
  const { t, language } = useSettings();
  switch (entry.type) {
    case "meal":
      return <span className="logged-detail">{mealNames(entry.meal)}</span>;
    case "dose":
      return entry.dose.note && <span className="logged-detail">{entry.dose.note}</span>;
    case "exercise": {
      const { startedAt, endedAt, note } = entry.session;
      const times = endedAt
        ? t("exerciseRange", { start: formatTime(startedAt, language), end: formatTime(endedAt, language) })
        : t("exerciseRunning");
      return <span className="logged-detail">{note ? `${times} · ${note}` : times}</span>;
    }
    case "blood":
      return entry.reading.note && <span className="logged-detail">{entry.reading.note}</span>;
  }
}
