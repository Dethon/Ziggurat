import { formatShortDay, formatTime } from "../../format";
import type { Language } from "../../i18n";

// "14:05", or "mon 13 14:05" when it was not in the last day.
export function when(iso: string, language: Language): string {
  const time = formatTime(iso, language);
  return Date.now() - Date.parse(iso) < 20 * 3_600_000 ? time : `${formatShortDay(iso, language)} ${time}`;
}
