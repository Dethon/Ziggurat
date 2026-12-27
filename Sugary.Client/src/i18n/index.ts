// Sugary's words, one module per area, each with its English and its Spanish side by side:
// meal, foods, widget, log, dose, record, cycle, settings, errors, camera, glucose.
import * as camera from "./camera";
import * as cycle from "./cycle";
import * as dose from "./dose";
import * as errors from "./errors";
import * as foods from "./foods";
import * as glucose from "./glucose";
import * as log from "./log";
import * as meal from "./meal";
import * as record from "./record";
import * as settings from "./settings";
import * as widget from "./widget";

const en = {
  ...meal.en,
  ...foods.en,
  ...widget.en,
  ...log.en,
  ...dose.en,
  ...record.en,
  ...cycle.en,
  ...settings.en,
  ...errors.en,
  ...camera.en,
  ...glucose.en,
};

export type Strings = typeof en;
export type StringKey = keyof Strings;

const es: Strings = {
  ...meal.es,
  ...foods.es,
  ...widget.es,
  ...log.es,
  ...dose.es,
  ...record.es,
  ...cycle.es,
  ...settings.es,
  ...errors.es,
  ...camera.es,
  ...glucose.es,
};

export type Language = "en" | "es";

export const dictionaries: Record<Language, Strings> = { en, es };

export interface Translate {
  (key: StringKey, values?: Record<string, string | number>): string;
  // The language it says things in, for a day or a time put in a sentence.
  readonly language: Language;
}

export function translator(language: Language): Translate {
  const say = (key: StringKey, values: Record<string, string | number> = {}) =>
    Object.entries(values).reduce(
      (text, [name, value]) => text.replaceAll(`{${name}}`, String(value)),
      dictionaries[language][key],
    );
  return Object.assign(say, { language });
}
