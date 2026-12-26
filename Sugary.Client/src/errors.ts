import { ApiError } from "./api";
import type { StringKey, Translate } from "./i18n";

// What the request was for, which decides how a failure is said. The server words its problems in
// English, or not at all, so none of its sentences is shown: every failure is said here, in her
// language. The exceptions are a label the model could not read and a pantry food it could not tell,
// whose reason the model wrote in her language.
export type Asking = "estimate" | "foodEstimate" | "label" | "product" | "save" | "deleteFood" | "load";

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
  // 409: somebody — or her other phone — changed the same field since the sheet opened.
  save: { 400: "errorNotSaved", 409: "errorChangedElsewhere" },
  // 409: a food a recipe still uses, deleted from a pantry that had not heard of the recipe.
  deleteFood: { 409: "foodInRecipe" },
  load: {},
};

// A turn the agent refused for the household, answered 403 with the refusal's code (the server's
// RefusalCodes): who can fix it is said, never the agent's English.
const REFUSED: Record<string, StringKey> = {
  "sugary-off": "refusalSugaryOff",
  "key-refused": "refusalKeyRefused",
  "out-of-credit": "refusalOutOfCredit",
  "plan-limit": "refusalPlanLimit",
  "plan-refused": "refusalPlanRefused",
  "without-key": "refusalWithoutKey",
  disabled: "refusalDisabled",
};

// Whose log may be read, answered 403 with a code of its own: somebody else's is read only, only a
// reader an owner let read everyone's opens it, and somebody Sugary is not on for opens nothing.
const NOT_YOURS: Record<string, StringKey> = {
  "viewing-read-only": "errorViewingReadOnly",
  "not-granted": "errorNotGranted",
  "sugary-not-yours": "errorSugaryNotYours",
};

// Who may use Sugary, or what day it is at home, could not be asked just now (SugaryApp's 503): whatever the
// request was for, it is to be made again.
const ACCOUNTS_UNAVAILABLE = "accounts-unavailable";

export function errorMessage(error: unknown, t: Translate, asking: Asking = "load"): string {
  if (error instanceof ApiError) {
    if (error.status === 403 && error.code && Object.hasOwn(NOT_YOURS, error.code)) {
      return t(NOT_YOURS[error.code]);
    }
    if (error.status === 403 && Object.hasOwn(REFUSED, error.message)) {
      return t(REFUSED[error.message]);
    }
    if (error.status === 0) {
      return t("errorOffline");
    }
    if (error.status === 503) {
      return t(error.code === ACCOUNTS_UNAVAILABLE ? "errorHouseholdUnreadable" : "errorNotConfigured");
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
