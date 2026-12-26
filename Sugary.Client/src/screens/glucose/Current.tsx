import type { ReactNode } from "react";
import { useMinute } from "../../clock";
import { Icon } from "../../components/Icon";
import { ageMinutes, ageText, band, formatGlucose, isStale, linkFailureText, trendOf, UNIT_LABEL } from "../../glucose";
import { useSettings } from "../../settings";
import type { GlucoseNow } from "../../types";
import { when } from "./when";

// Where she is now: her newest reading, how old it is, and what stopped the next from arriving.
export function Current({ now, fetchedAt, addBlood }: { now: GlucoseNow; fetchedAt: number; addBlood?: ReactNode }) {
  const { t, language } = useSettings();
  const clock = useMinute();
  const { reading, link, unit } = now;
  if (!reading) {
    return (
      <section className="card glucose-now" aria-labelledby="glucose-now-title">
        <h2 id="glucose-now-title" className="section-title">
          {t("glucoseNoReading")}
        </h2>
        <p className="muted small">{t("glucoseNoReadingHint")}</p>
        {addBlood}
      </section>
    );
  }

  const minutes = ageMinutes(reading.ageSeconds, fetchedAt, Math.max(clock, fetchedAt));
  const stale = isStale(minutes);
  const trend = trendOf(reading.trend);
  const value = formatGlucose(reading.mgPerDl, unit, language);
  const age = ageText(minutes, t);
  return (
    <section
      className={`card glucose-now glucose-${band(reading.mgPerDl, now.targetLow, now.targetHigh)}${stale ? " glucose-stale" : ""}`}
      aria-label={t("glucoseReadingSpoken", { value, unit: UNIT_LABEL[unit], trend: t(trend.label), age })}
    >
      <div className="glucose-reading" aria-hidden="true">
        <span className="glucose-value">{value}</span>
        <span className="glucose-unit">{UNIT_LABEL[unit]}</span>
        <span className="glucose-trend" style={{ transform: `rotate(${trend.rotation}deg)` }}>
          <Icon name={trend.icon} size={40} />
        </span>
      </div>
      <div className="glucose-foot">
        <p className="glucose-meta" aria-hidden="true">
          {t(trend.label)} · {age}
        </p>
        {addBlood}
      </div>
      {stale && (
        <p className="notice notice-caution">
          <Icon name="clock" size={18} />
          <span>{t("glucoseStale")}</span>
        </p>
      )}
      {link?.lastFailure && link.failingSince && (
        <p className="notice notice-caution" role="status">
          <Icon name="alert" size={18} />
          <span>
            {t("glucoseFailingSince", { time: when(link.failingSince, language) })} {linkFailureText(link.lastFailure, t)}
          </span>
        </p>
      )}
    </section>
  );
}
