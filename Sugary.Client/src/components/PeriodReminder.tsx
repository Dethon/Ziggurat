import { useEffect, useState } from "react";
import { api } from "../api";
import { askNow } from "../edit";
import { pushState, turnOn, type PushState } from "../push";
import { useSettings } from "../settings";
import { useTries } from "../trying";
import { Icon } from "./Icon";

// Her phones told three days before her period (the server's PeriodReminders): off until she turns it
// on, since it shows on a lock screen. Turning it on here also lets this phone show reminders.
export function PeriodReminder() {
  const { t, language } = useSettings();
  const [on, setOn] = useState<boolean | null>(null);
  const [phone, setPhone] = useState<PushState | null>(null);
  const [publicKey, setPublicKey] = useState<string | null>(null);
  const { busy, error, tap } = useTries();

  useEffect(() => {
    api.cycleReminder().then(({ on }) => setOn(on), () => setOn(null));
    api.push().then(
      async ({ publicKey }) => {
        setPublicKey(publicKey);
        setPhone(await pushState(publicKey));
      },
      () => setPhone("unavailable"),
    );
  }, []);

  async function change(next: boolean) {
    if (next && phone === "off" && publicKey) {
      setPhone(await turnOn(publicKey, language));
    }
    return api.setCycleReminder(next);
  }
  const turn = (next: boolean) => void tap(() => askNow(change(next), t, { saved: ({ on }) => setOn(on) }));

  if (on === null || phone === null || phone === "unavailable") {
    return null;
  }
  return (
    <div className="period-reminder">
      {on ? (
        <p className="period-reminder-on">
          <Icon name="bell" size={18} />
          <span>{t("periodReminderOn")}</span>
          <button type="button" className="button button-quiet button-small" disabled={busy} onClick={() => turn(false)}>
            {t("remindersTurnOff")}
          </button>
        </p>
      ) : (
        <button type="button" className="button button-secondary" disabled={busy} onClick={() => turn(true)}>
          <Icon name="bell" size={20} />
          {t("periodReminderTurnOn")}
        </button>
      )}
      {on && phone === "off" && (
        <p className="period-reminder-here muted small">
          <span>{t("periodReminderNotHere")}</span>
          <button type="button" className="button button-quiet button-small" disabled={busy} onClick={() => turn(true)}>
            {t("remindersTurnOn")}
          </button>
        </p>
      )}
      {on && (phone === "denied" || phone === "unsupported") && (
        <p className="muted small">{t(phone === "denied" ? "remindersDenied" : "remindersUnsupported")}</p>
      )}
      {error && (
        <p className="notice notice-error" role="alert">
          <Icon name="alert" size={18} /> <span>{error}</span>
        </p>
      )}
    </div>
  );
}
