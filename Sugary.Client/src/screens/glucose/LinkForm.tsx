import { useId, useState } from "react";
import { api } from "../../api";
import { Icon } from "../../components/Icon";
import { errorMessage } from "../../errors";
import { REGIONS } from "../../glucose";
import { useSettings } from "../../settings";

// Her LibreLinkUp account: linked the first time, or again after its password changed.
export function LinkForm({ email: kept = "", onLinked }: { email?: string; onLinked: () => void }) {
  const { t } = useSettings();
  const [email, setEmail] = useState(kept);
  const [password, setPassword] = useState("");
  const [region, setRegion] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const id = useId();

  async function link() {
    setBusy(true);
    setError(null);
    try {
      await api.linkGlucose({ email: email.trim(), password, region: region || null });
      setPassword("");
      onLinked();
    } catch (failure) {
      setError(errorMessage(failure, t, "save"));
    } finally {
      setBusy(false);
    }
  }

  return (
    <form
      className="sheet-form"
      onSubmit={(event) => {
        event.preventDefault();
        void link();
      }}
    >
      <label className="field">
        <span className="field-label">{t("glucoseEmail")}</span>
        <input type="email" required autoComplete="off" value={email} onChange={(event) => setEmail(event.target.value)} />
      </label>
      <label className="field">
        <span className="field-label">{t("glucosePassword")}</span>
        <input
          type="password"
          required
          autoComplete="new-password"
          value={password}
          onChange={(event) => setPassword(event.target.value)}
        />
        <span className="muted small">{t("glucosePasswordKept")}</span>
      </label>
      <label className="field" htmlFor={`${id}-region`}>
        <span className="field-label">{t("glucoseRegion")}</span>
        <select id={`${id}-region`} value={region} onChange={(event) => setRegion(event.target.value)}>
          <option value="">{t("glucoseRegionAuto")}</option>
          {REGIONS.map((code) => (
            <option key={code} value={code}>
              {code.toUpperCase()}
            </option>
          ))}
        </select>
        <span className="muted small">{t("glucoseRegionHint")}</span>
      </label>
      {error && (
        <p className="notice notice-error" role="alert">
          <Icon name="alert" size={18} /> <span>{error}</span>
        </p>
      )}
      <button type="submit" className="button button-primary" disabled={busy || email.trim() === "" || password === ""}>
        {t(busy ? "glucoseLinking" : "glucoseLink")}
      </button>
    </form>
  );
}
