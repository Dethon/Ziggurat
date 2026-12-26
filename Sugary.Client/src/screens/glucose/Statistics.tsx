import { Icon } from "../../components/Icon";
import { formatDayTime, locale } from "../../format";
import { formatGlucose, formatShare, HIGH, LOW, UNIT_LABEL, VERY_HIGH, VERY_LOW } from "../../glucose";
import { useSettings } from "../../settings";
import type { GlucosePoint, GlucoseStatistics, GlucoseUnit } from "../../types";

// What a clinic would read off the period: her time in each band, and the figures under it.
export function Statistics({ figures, unit }: { figures: GlucoseStatistics; unit: GlucoseUnit }) {
  const { t, language } = useSettings();
  const threshold = (mgPerDl: number) => formatGlucose(mgPerDl, unit, language);
  const bands = [
    { key: "veryHigh", label: t("statsVeryHigh", { n: threshold(VERY_HIGH) }), share: figures.veryHigh },
    { key: "high", label: t("statsHigh", { n: threshold(HIGH) }), share: figures.high },
    {
      key: "inRange",
      label: t("statsInRange", { low: threshold(figures.targetLow), high: threshold(figures.targetHigh) }),
      share: figures.inRange,
    },
    { key: "low", label: t("statsLow", { n: threshold(LOW) }), share: figures.low },
    { key: "veryLow", label: t("statsVeryLow", { n: threshold(VERY_LOW) }), share: figures.veryLow },
  ];
  return (
    <section className="card" aria-labelledby="stats-title">
      <h2 id="stats-title" className="section-title">
        {t("statsTitle")}
      </h2>
      {figures.count === 0 || figures.mean === null ? (
        <p className="muted small">{t("curveEmpty")}</p>
      ) : (
        <>
          <ul className="glucose-bands">
            {bands.map(({ key, label, share }) => (
              <li key={key} className={`glucose-band glucose-band-${key}`}>
                <span className="glucose-band-label">{label}</span>
                <span className="glucose-band-value">{formatShare(share ?? 0, language)}</span>
                <span className="glucose-band-bar" aria-hidden="true">
                  <span style={{ width: `${Math.round((share ?? 0) * 100)}%` }} />
                </span>
              </li>
            ))}
          </ul>
          <p className="muted small">{t("statsCumulative")}</p>
          <dl className="glucose-figures">
            {figures.highest && <Extreme label={t("statsHighest")} point={figures.highest} unit={unit} />}
            {figures.lowest && <Extreme label={t("statsLowest")} point={figures.lowest} unit={unit} />}
            <div>
              <dt>{t("statsMean")}</dt>
              <dd>
                {formatGlucose(figures.mean, unit, language)} <span className="muted">{UNIT_LABEL[unit]}</span>
              </dd>
            </div>
            <div>
              <dt>{t("statsGmi")}</dt>
              <dd>{figures.gmi === null ? "" : `${figures.gmi.toLocaleString(locale(language), { maximumFractionDigits: 1, minimumFractionDigits: 1 })}%`}</dd>
            </div>
            <div>
              <dt>{t("statsCv")}</dt>
              <dd>{figures.cv === null ? "" : formatShare(figures.cv, language)}</dd>
            </div>
            <div>
              <dt>{t("statsCoverage")}</dt>
              <dd>
                {formatShare(figures.coverage, language)}
                <span className="glucose-figure-note">{t("statsReadings", { n: figures.count })}</span>
              </dd>
            </div>
          </dl>
          {figures.coverage < 0.7 && (
            <p className="notice">
              <Icon name="info" size={18} />
              <span>{t("statsLowCoverage", { n: Math.round(figures.coverage * 100) })}</span>
            </p>
          )}
        </>
      )}
    </section>
  );
}

function Extreme({ label, point, unit }: { label: string; point: GlucosePoint; unit: GlucoseUnit }) {
  const { language } = useSettings();
  return (
    <div>
      <dt>{label}</dt>
      <dd>
        {formatGlucose(point.mgPerDl, unit, language)} <span className="muted">{UNIT_LABEL[unit]}</span>
        <span className="glucose-figure-note">{formatDayTime(point.at, language)}</span>
      </dd>
    </div>
  );
}
