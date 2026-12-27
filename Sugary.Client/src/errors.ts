import { ApiError } from "./api";
import type refusals from "./cases/refusals.json";
import { formatDays, formatDayTime } from "./format";
import type { Language, StringKey, Translate } from "./i18n";

// What the request was for, which decides how a failure is said. The server words its problems in
// English, or not at all, so none of its sentences is shown: every failure is said here, in her
// language. The exceptions are a label the model could not read and a pantry food it could not tell,
// whose reason the model wrote in her language.
export type Asking = "estimate" | "foodEstimate" | "label" | "product" | "save" | "load";

const SAID: Record<Asking, Partial<Record<number, StringKey>>> = {
  // 400: a photo or clip refused (type, size, length, unreadable); 500: clips cannot be read here.
  estimate: { 400: "errorMediaRefused", 500: "errorClipsDown", 502: "errorUnreadable", 504: "errorTimeout" },
  foodEstimate: {
    400: "foodEstimateMediaRefused",
    500: "foodEstimateClipsDown",
    502: "foodEstimateNoAnswer",
    504: "foodEstimateTimeout",
  },
  label: { 400: "labelRefused", 502: "labelNoAnswer", 504: "labelTimeout" },
  product: { 400: "productBadCode", 502: "productNoAnswer", 504: "productNoAnswer" },
  save: { 400: "errorNotSaved" },
  load: {},
};

// A turn the agent refused for the household, answered 403 with the agent's own code for it
// (RefusalCodes): who can fix it is said, never the agent's English.
const TURN_REFUSED: Record<string, StringKey> = {
  "sugary-off": "refusalSugaryOff",
  "key-refused": "refusalKeyRefused",
  "out-of-credit": "refusalOutOfCredit",
  "plan-limit": "refusalPlanLimit",
  "plan-refused": "refusalPlanRefused",
  "without-key": "refusalWithoutKey",
  disabled: "refusalDisabled",
};

// Every code the server refuses with, and the facts each comes with.
export type RefusalCode = keyof typeof refusals;

// Her log changed meanwhile, on another phone or another screen, and what she asked no longer fits it: each says
// what is in the way.
const LOG_CHANGED = {
  "session-running": "exerciseAlreadyRunning",
  "meal-gone": "doseMealGone",
  "day-taken": "measurementDayTaken",
  "pen-not-newer": "penNotNewer",
  "pen-after-replacement": "penAfterReplacement",
  "period-overlaps": "periodOverlaps",
  "period-still-open": "periodStillOpen",
  "ingredient-gone": "recipeIngredientGone",
  "food-in-use": "foodInRecipe",
} as const satisfies Partial<Record<RefusalCode, StringKey>>;

// What she is told for each. A sentence names a fact by the name the server sends it under ({since}, {max}).
export const REFUSALS: Record<RefusalCode, StringKey> = {
  ...LOG_CHANGED,

  // A value no record can have. The sheets hold a save for most of these before the server is asked.
  "no-time": "errorNoTime",
  "no-day": "errorNoTime",
  "in-future": "errorInFuture",
  "ends-before-start": "periodEndBeforeStart",
  "bad-name": "errorBadName",
  "note-too-long": "errorNoteTooLong",
  "unknown-word": "errorNotSaved",
  // Its bounds are in mg/dL, whichever unit she reads in.
  "blood-out-of-range": "errorNotSaved",
  "units-not-above-zero": "unitsAboveZero",
  "too-many-units": "unitsAtMost",
  "units-too-fine": "unitsDecimals",
  "session-too-long": "minutesAtMost",
  "no-items": "errorNotSaved",
  "too-many-items": "errorNotSaved",
  "carbs-out-of-order": "errorNotSaved",
  "bad-photo": "errorMediaRefused",
  "pen-days-out-of-range": "penDays",
  "period-too-long": "periodTooLong",
  "diagnosed-before-birth": "diagnosedBeforeBirth",
  "height-out-of-range": "heightOutOfRange",
  "weight-out-of-range": "weightOutOfRange",
  "food-without-carbs": "errorNotSaved",
  "density-out-of-range": "errorNotSaved",
  "portion-out-of-range": "errorNotSaved",
  "portion-carbs-out-of-range": "errorNotSaved",
  "bad-barcode": "productBadCode",
  "recipe-without-yield": "errorNotSaved",
  "cooked-weight-out-of-range": "recipeCookedTooMuch",
  "servings-out-of-range": "recipeTooManyServings",
  "no-ingredients": "recipeNoIngredients",
  "too-many-ingredients": "recipeTooManyIngredients",
  "amount-out-of-range": "recipeAmountTooMuch",
  "ingredient-twice": "errorNotSaved",

  // The LibreLinkUp account, refused as she links, chooses or saves. A rate limit or an outage here is hers to
  // retry; on the link's own state it is the poller's (linkFailureText).
  "missing-credentials": "linkMissing",
  "unknown-region": "linkBadRegion",
  "credentials-refused": "linkCredentialsRefused",
  "step-required": "linkStepRequired",
  "no-connections": "linkNoConnections",
  "unknown-connection": "linkUnknownConnection",
  "rate-limited": "linkRateLimitedNow",
  unavailable: "linkUnavailableNow",
  "not-linked": "errorDeletedElsewhere",
  "linking-off": "linkingOff",
  "bad-range": "glucoseRangeProblem",

  // Whose log may be read: somebody else's is read only, only a reader an owner let read everyone's opens it,
  // and somebody Sugary is not on for opens nothing.
  "viewing-read-only": "errorViewingReadOnly",
  "not-granted": "errorNotGranted",
  "sugary-not-yours": "errorSugaryNotYours",
  // Who may use Sugary, or what day it is at home, could not be asked just now: whatever the request was for,
  // it is to be made again.
  "accounts-unavailable": "errorHouseholdUnreadable",

  // Nothing of hers to change: the app itself asked wrongly.
  "bad-subscription": "errorGeneric",
  "unknown-unit": "errorGeneric",
  "bad-window": "errorGeneric",
  "window-too-long": "errorGeneric",
  "bad-period": "errorGeneric",
  "bad-view": "errorGeneric",
  "household-suspended": "errorGeneric",
  "no-session": "errorGeneric",
  "bad-widget-request": "errorGeneric",
};

const known = (code: string | null): code is RefusalCode => code !== null && Object.hasOwn(REFUSALS, code);

// Whether what she asked was refused over something the screen behind has not heard of yet.
export function logChanged(error: unknown): boolean {
  return error instanceof ApiError && known(error.code) && Object.hasOwn(LOG_CHANGED, error.code);
}

// The facts a refusal came with, or null where it is another one, or no refusal.
export function factsOf<C extends RefusalCode>(error: unknown, code: C): (typeof refusals)[C] | null {
  return error instanceof ApiError && error.code === code ? (error.facts as (typeof refusals)[C]) : null;
}

const DAY = /^\d{4}-\d{2}-\d{2}$/;
const INSTANT = /^\d{4}-\d{2}-\d{2}T/;

// A refusal's facts as a sentence says them: a day as her calendar writes it, an instant on the phone's clock.
function spoken(facts: Readonly<Record<string, unknown>>, language: Language): Record<string, string | number> {
  const thisYear = String(new Date().getFullYear());
  const say = (fact: string) =>
    DAY.test(fact) ? formatDays(fact, fact, language, thisYear) : INSTANT.test(fact) ? formatDayTime(fact, language) : fact;
  return Object.fromEntries(
    Object.entries(facts).flatMap(([name, fact]): [string, string | number][] =>
      typeof fact === "string" ? [[name, say(fact)]] : typeof fact === "number" ? [[name, fact]] : [],
    ),
  );
}

export function errorMessage(error: unknown, t: Translate, asking: Asking = "load"): string {
  if (error instanceof ApiError) {
    if (known(error.code)) {
      return t(REFUSALS[error.code], spoken(error.facts, t.language));
    }
    if (error.status === 403 && Object.hasOwn(TURN_REFUSED, error.message)) {
      return t(TURN_REFUSED[error.message]);
    }
    if (error.status === 0) {
      return t("errorOffline");
    }
    if (error.status === 503) {
      return t("errorNotConfigured");
    }
    const said = SAID[asking][error.status];
    if (said) {
      return t(said);
    }
  }
  return t("errorGeneric");
}

// A label the model could not read is an answer, not a failure: its reason is shown as it came (the
// model writes it in her language), and with none the app says so.
export function labelFailureMessage(error: unknown, t: Translate): string {
  if (error instanceof ApiError && error.status === 422) {
    return error.message || t("labelUnreadable");
  }
  return errorMessage(error, t, "label");
}

// A pantry food the model could not tell (several foods, a whole meal, nothing it recognised) is an
// answer too, said as a label's is.
export function foodEstimateFailureMessage(error: unknown, t: Translate): string {
  if (error instanceof ApiError && error.status === 422) {
    return error.message || t("foodEstimateNotUnderstood");
  }
  return errorMessage(error, t, "foodEstimate");
}
