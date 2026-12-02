import { api } from "../api";
import { accountUrl } from "../signin";
import { Icon } from "../components/Icon";
import { SliceMark } from "../components/Wordmark";
import type { Language } from "../i18n";
import { useSettings, type RationSize } from "../settings";
import { THEMES } from "../theme";
import type { Profile } from "../types";
import { PensCard } from "./PensCard";
import { ProfileCard } from "./ProfileCard";
import { WidgetCard } from "./WidgetCard";

const EXPORTS = [
  { table: "meals", label: "exportMeals" },
  { table: "items", label: "exportItems" },
  { table: "doses", label: "exportDoses" },
  { table: "exercise", label: "exportExercise" },
  { table: "blood-readings", label: "exportBloodReadings" },
  { table: "periods", label: "exportPeriods" },
  { table: "day-notes", label: "exportDayNotes" },
  { table: "foods", label: "exportFoods" },
  { table: "profile", label: "exportProfile" },
  { table: "heights", label: "exportHeights" },
  { table: "weights", label: "exportWeights" },
  { table: "pens", label: "exportPens" },
] as const;

const RATION_SIZES: RationSize[] = [10, 15];
const LANGUAGES: { code: Language; name: string }[] = [
  { code: "es", name: "Español" },
  { code: "en", name: "English" },
];

// `readOnly` while somebody else's log is open: their profile, measurements and pens are shown and
// nothing of theirs changes. The ration size, language and theme are this device's, so stay its own.
export function SettingsScreen({
  profile,
  onProfile,
  readOnly = false,
}: {
  profile: Profile;
  onProfile: (profile: Profile) => void;
  readOnly?: boolean;
}) {
  const { t, rationSize, language, theme, update } = useSettings();

  return (
    <div className="screen">
      <h1 className="marked">
        <Icon name="sliders" size={28} />
        {t("settingsTitle")}
      </h1>

      {/* Her cards, in two columns on a desktop. */}
      <div className="cards">
        <ProfileCard profile={profile} onChange={onProfile} readOnly={readOnly} />

        <PensCard readOnly={readOnly} />

        <WidgetCard />

        <section className="card setting" aria-labelledby="ration-title">
          <h2 id="ration-title">{t("rationSize")}</h2>
          <div className="segmented" role="group" aria-labelledby="ration-title">
            {RATION_SIZES.map((size) => (
              <button
                key={size}
                type="button"
                className={rationSize === size ? "segment segment-on" : "segment"}
                aria-pressed={rationSize === size}
                onClick={() => update({ rationSize: size })}
              >
                {t("grams", { n: size })}
              </button>
            ))}
          </div>
          <p className="muted small">{t("rationSizeHint")}</p>
        </section>

        <section className="card setting" aria-labelledby="language-title">
          <h2 id="language-title">{t("language")}</h2>
          <div className="segmented" role="group" aria-labelledby="language-title">
            {LANGUAGES.map((option) => (
              <button
                key={option.code}
                type="button"
                lang={option.code}
                className={language === option.code ? "segment segment-on" : "segment"}
                aria-pressed={language === option.code}
                onClick={() => update({ language: option.code })}
              >
                {option.name}
              </button>
            ))}
          </div>
        </section>

        <section className="card setting" aria-labelledby="theme-title">
          <h2 id="theme-title">{t("theme")}</h2>
          <div className="segmented" role="group" aria-labelledby="theme-title">
            {THEMES.map((option) => (
              <button
                key={option}
                type="button"
                className={theme === option ? "segment segment-on" : "segment"}
                aria-pressed={theme === option}
                onClick={() => update({ theme: option })}
              >
                {t(`theme_${option}`)}
              </button>
            ))}
          </div>
        </section>

        <section className="card setting" aria-labelledby="data-title">
          <div>
            <h2 id="data-title">{t("exportTitle")}</h2>
            <p className="muted small">{t("exportHint")}</p>
          </div>
          <ul className="rows">
            {EXPORTS.map(({ table, label }) => (
              <li key={table}>
                <a className="row-link" href={api.exportUrl(table)} download>
                  <Icon name="file" />
                  <span>{t(label)}</span>
                  <span className="row-tag">CSV</span>
                  <Icon name="download" size={20} />
                </a>
              </li>
            ))}
          </ul>
        </section>

        <details className="card setting about">
          <summary>
            <h2>{t("about")}</h2>
            <Icon name="chevron" size={20} />
          </summary>
          <p className="muted">{t("aboutText")}</p>
        </details>
      </div>

      {/* Signing in and out is the deployment's, once for every app: its account page lists the
          person's passkeys and devices and ends a device's session, and leads back here. A full
          load, which the installed app's worker passes to the network. */}
      <a className="row-button account" href={accountUrl(window.location.href)}>
        <Icon name="person" size={20} />
        <span>{t("account")}</span>
      </a>

      <p className="colophon">
        <SliceMark />
        Sugary · {t("tagline")}
      </p>
    </div>
  );
}
