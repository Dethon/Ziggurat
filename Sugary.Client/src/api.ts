import { asDayNote, emptyDay } from "./days";
import type { ExportTable } from "./exports";
import type {
  BloodReading,
  CyclePhases,
  DayEntry,
  DayNote,
  Dose,
  EstimatedFood,
  Exercise,
  Food,
  GlucoseCurve,
  GlucoseLink,
  GlucoseNow,
  GlucoseSettings,
  GlucoseStatistics,
  GlucoseView,
  LinkGlucose,
  Meal,
  MealEstimate,
  PackagedFood,
  Pen,
  Profile,
  Measurement,
  SaveMeasurement,
  Period,
  Recipe,
  SaveDose,
  SaveBloodReading,
  SaveExercise,
  SaveFood,
  SaveMeal,
  SavePen,
  SavePeriod,
  SavePushSubscription,
  SaveRecipe,
  SessionState,
  WidgetMinted,
  WidgetState,
} from "./types";

export class ApiError extends Error {
  constructor(
    readonly status: number,
    message: string,
    // Why the server refused, by its own code (its RefusalCode).
    readonly code: string | null = null,
    // The record as it is now, on a save refused because it changed elsewhere (the server's StaleEdits).
    readonly current: unknown = null,
    // The problem's own fields: a code's facts are among them.
    readonly facts: Readonly<Record<string, unknown>> = {},
  ) {
    super(message);
  }
}

export const UNAUTHORIZED_EVENT = "sugary:unauthorized";
export const SUSPENDED_EVENT = "sugary:suspended";

// The proxy's session check refuses a suspended household's every call 403 and says so in a header
// of its own, which the app's own 403s (Sugary turned off, a refused key) never carry.
export function isSuspension(response: Response): boolean {
  return response.status === 403 && response.headers.get("X-Ziggurat-Refusal") === "suspended";
}

// Whose log the app is showing, when it is somebody else's (a reader an owner let read everyone's):
// every address the app asks names that person, so the server reads their log, read only. Null is
// her own, named by nothing. Set before the screens of that log mount, so none asks for the wrong one.
let viewing: string | null = null;

export function setViewing(userId: string | null): void {
  viewing = userId;
}

// The pantry and what fills it are the household's, whoever's log is open: asked, and changed, as nobody's.
const HOUSEHOLD = ["/api/foods", "/api/recipes", "/api/products", "/api/labels", "/api/food-estimates"];

function household(address: string): boolean {
  const path = address.split("?")[0];
  return HOUSEHOLD.some((root) => path === root || path.startsWith(`${root}/`));
}

export function withPerson(address: string, person: string | null = viewing): string {
  return person === null || household(address)
    ? address
    : `${address}${address.includes("?") ? "&" : "?"}person=${encodeURIComponent(person)}`;
}

// How long an answer about her records is waited for. A phone that changes network halfway can wait minutes for one
// that is not coming, with a walk neither started nor stopped and nothing said.
const ANSWER_MS = 20_000;
// A meal takes its photo along, which a poor signal is slow to send.
const PHOTO_MS = 60_000;
// Answered by a model, the product database or LibreLinkUp: the server keeps its own limit on each, and says so.
const AS_LONG_AS_IT_TAKES = null;

// No connection, a connection that broke before the whole answer was here, and an answer that is not coming are one
// thing to her: status 0. What she asked may have been done all the same.
async function heard<T>(within: number | null, ask: (signal: AbortSignal) => Promise<T>): Promise<T> {
  const limit = new AbortController();
  const timer = within === null ? undefined : setTimeout(() => limit.abort(), within);
  try {
    return await ask(limit.signal);
  } catch (failure) {
    throw failure instanceof ApiError || failure instanceof SyntaxError ? failure : new ApiError(0, "");
  } finally {
    clearTimeout(timer);
  }
}

const request = <T>(path: string, init?: RequestInit, within: number | null = ANSWER_MS): Promise<T> =>
  heard(within, async (signal) => {
    const response = await fetch(withPerson(`/api${path}`), { credentials: "same-origin", signal, ...init });

    // The proxy answers a call whose session is gone 401, never a redirect, so the page can send the
    // person to sign in (App).
    if (response.status === 401) {
      window.dispatchEvent(new Event(UNAUTHORIZED_EVENT));
    }
    if (isSuspension(response)) {
      window.dispatchEvent(new Event(SUSPENDED_EVENT));
    }
    if (!response.ok) {
      const problem = await response.json().catch(() => null);
      throw new ApiError(
        response.status,
        problem?.detail ?? problem?.title ?? "",
        typeof problem?.code === "string" ? problem.code : null,
        problem?.current ?? null,
        problem ?? {},
      );
    }
    return response.status === 204 ? (undefined as T) : ((await response.json()) as T);
  });

const json = (method: string, body: unknown): RequestInit => ({
  method,
  headers: { "Content-Type": "application/json" },
  body: JSON.stringify(body),
});

// A new record under the name it is sent by, where it may be sent again: the answer to a save can be lost after the
// server kept it, and by its name it is found there and saved as it now says, never made twice (SentAgain).
const named = (path: string, id?: string) => (id ? `${path}?id=${id}` : path);

// A record of hers deleted. One gone already, from another of her phones, is as deleted as she asked.
const remove = (path: string) =>
  request<void>(path, { method: "DELETE" }).catch((failure) => {
    if (!(failure instanceof ApiError && failure.status === 404)) {
      throw failure;
    }
  });

export interface EstimateInput {
  photos: Blob[];
  // A short film around the plate, as the phone recorded it. The server makes it small, drops its
  // sound and takes stills from it, so it goes as it is.
  clip: Blob | null;
  description: string;
  clarifications: string;
  // What the person has already added themselves, so the model leaves it out.
  counted: string;
  language: string;
  // The conversation the meal's first estimate opened. Set, the request is her answers to it.
  conversationId: string | null;
}

export interface FoodEstimateInput {
  photos: Blob[];
  clip: Blob | null;
  description: string;
  language: string;
}

// Her answers continue the conversation, whose first message already holds the photos, the clip
// and her words, so a follow-up sends none of them again.
export function estimateForm(input: EstimateInput): FormData {
  const form = new FormData();
  if (input.conversationId) {
    form.append("conversationId", input.conversationId);
  } else {
    input.photos.forEach((photo, index) => form.append("photos", photo, `meal-${index}.jpg`));
    if (input.clip) {
      form.append("clip", input.clip, input.clip instanceof File ? input.clip.name : "meal.mp4");
    }
    form.append("description", input.description);
  }
  form.append("clarifications", input.clarifications);
  form.append("counted", input.counted);
  form.append("language", input.language);
  return form;
}

// The most the server answers in one page of meals, doses or sessions.
const RECORD_PAGE = 200;

// A page of a list, newest first, bounded to what happened since `from` and before `to` where they are given.
const pageOf = <T>(path: string, from: string | null, skip: number, take: number, to: string | null = null) =>
  request<T[]>(
    `${path}?skip=${skip}&take=${take}${from ? `&from=${encodeURIComponent(from)}` : ""}${to ? `&to=${encodeURIComponent(to)}` : ""}`,
  );

// All of a list since `from` (the whole of it, with none), newest first, a page at a time.
async function everyPage<T>(page: (skip: number) => Promise<T[]>): Promise<T[]> {
  const all: T[] = [];
  for (;;) {
    const next = await page(all.length);
    all.push(...next);
    if (next.length < RECORD_PAGE) {
      return all;
    }
  }
}

export const api = {
  session: () => request<SessionState>("/session"),

  estimate: (input: EstimateInput, signal?: AbortSignal) =>
    request<MealEstimate>("/estimates", { method: "POST", body: estimateForm(input), signal }, AS_LONG_AS_IT_TAKES),

  readLabel(photo: Blob, language: string) {
    const form = new FormData();
    form.append("photo", photo, "label.jpg");
    form.append("language", language);
    return request<PackagedFood>("/labels", { method: "POST", body: form }, AS_LONG_AS_IT_TAKES);
  },

  // A food with no barcode, worked out by the model from her words, photos or a clip; never kept from here.
  estimateFood(input: FoodEstimateInput, signal?: AbortSignal) {
    const form = new FormData();
    input.photos.forEach((photo, index) => form.append("photos", photo, `food-${index}.jpg`));
    if (input.clip) {
      form.append("clip", input.clip, input.clip instanceof File ? input.clip.name : "food.mp4");
    }
    form.append("description", input.description);
    form.append("language", input.language);
    return request<EstimatedFood>("/food-estimates", { method: "POST", body: form, signal }, AS_LONG_AS_IT_TAKES);
  },

  product: (barcode: string) => request<PackagedFood>(`/products/${encodeURIComponent(barcode)}`, undefined, AS_LONG_AS_IT_TAKES),

  meals: (skip = 0, take = 50) => pageOf<Meal>("/meals", null, skip, take),
  mealsBefore: (to: string, take: number) => pageOf<Meal>("/meals", null, 0, take, to),
  allMeals: (from: string | null) => everyPage((skip) => pageOf<Meal>("/meals", from, skip, RECORD_PAGE)),
  createMeal: (meal: SaveMeal, id?: string) => request<Meal>(named("/meals", id), json("POST", meal), PHOTO_MS),
  // `loaded` is what the sheet opened with: the server keeps whatever another phone changed since.
  updateMeal: (id: string, meal: SaveMeal, loaded: SaveMeal) =>
    request<Meal>(`/meals/${id}`, json("PUT", { ...meal, loaded })),
  deleteMeal: (id: string) => remove(`/meals/${id}`),
  photoUrl: (id: string) => withPerson(`/api/meals/${id}/photo`),
  // The photo kept with a meal, to send with a correction of it.
  mealPhoto: (id: string): Promise<Blob> =>
    heard(PHOTO_MS, async (signal) => {
      const response = await fetch(api.photoUrl(id), { credentials: "same-origin", signal });
      if (!response.ok) {
        throw new ApiError(response.status, "");
      }
      return response.blob();
    }),

  allDoses: (from: string | null) => everyPage((skip) => pageOf<Dose>("/doses", from, skip, RECORD_PAGE)),
  createDose: (dose: SaveDose, id?: string) => request<Dose>(named("/doses", id), json("POST", dose)),
  updateDose: (id: string, dose: SaveDose, loaded: SaveDose) =>
    request<Dose>(`/doses/${id}`, json("PUT", { ...dose, loaded })),
  deleteDose: (id: string) => remove(`/doses/${id}`),

  // By when each session started.
  allExercise: (from: string | null) => everyPage((skip) => pageOf<Exercise>("/exercise", from, skip, RECORD_PAGE)),
  createExercise: (session: SaveExercise, id?: string) => request<Exercise>(named("/exercise", id), json("POST", session)),
  updateExercise: (id: string, session: SaveExercise, loaded: SaveExercise) =>
    request<Exercise>(`/exercise/${id}`, json("PUT", { ...session, loaded })),
  deleteExercise: (id: string) => remove(`/exercise/${id}`),
  allBloodReadings: (from: string | null) =>
    everyPage((skip) => pageOf<BloodReading>("/blood-readings", from, skip, RECORD_PAGE)),
  createBloodReading: (reading: SaveBloodReading, id?: string) => request<BloodReading>(named("/blood-readings", id), json("POST", reading)),
  updateBloodReading: (id: string, reading: SaveBloodReading, loaded: SaveBloodReading) =>
    request<BloodReading>(`/blood-readings/${id}`, json("PUT", { ...reading, loaded })),
  deleteBloodReading: (id: string) => remove(`/blood-readings/${id}`),

  // What she called her other sessions, the latest first, for Otro to offer back.
  exerciseNames: () => request<string[]>("/exercise/names"),

  // All of them, newest first: a few a year, and the forecast reads every one.
  pens: () => request<Pen[]>("/pens"),
  createPen: (pen: SavePen, id?: string) => request<Pen>(named("/pens", id), json("POST", pen)),
  updatePen: (id: string, pen: SavePen, loaded: SavePen) =>
    request<Pen>(`/pens/${id}`, json("PUT", { ...pen, loaded })),
  deletePen: (id: string) => remove(`/pens/${id}`),
  push: () => request<{ publicKey: string | null }>("/push"),
  savePushSubscription: (subscription: SavePushSubscription) =>
    request<void>("/push/subscription", json("PUT", subscription)),
  deletePushSubscription: (endpoint: string) =>
    request<void>(`/push/subscription?endpoint=${encodeURIComponent(endpoint)}`, { method: "DELETE" }),
  profile: () => request<Profile>("/profile"),
  saveProfile: (profile: Profile, loaded: Profile) => request<Profile>("/profile", json("PUT", { ...profile, loaded })),
  measurements: () => request<Measurement[]>("/measurements"),
  createMeasurement: (measurement: SaveMeasurement, id?: string) => request<Measurement>(named("/measurements", id), json("POST", measurement)),
  updateMeasurement: (id: string, measurement: SaveMeasurement, loaded: SaveMeasurement) =>
    request<Measurement>(`/measurements/${id}`, json("PUT", { ...measurement, loaded })),
  deleteMeasurement: (id: string) => remove(`/measurements/${id}`),
  periods: () => request<Period[]>("/periods"),
  createPeriod: (period: SavePeriod, id?: string) => request<Period>(named("/periods", id), json("POST", period)),
  updatePeriod: (id: string, period: SavePeriod, loaded: SavePeriod) =>
    request<Period>(`/periods/${id}`, json("PUT", { ...period, loaded })),
  deletePeriod: (id: string) => remove(`/periods/${id}`),
  // Her newest reading with her link's state; then her curve over a window and a clinic's figures.
  widget: () => request<WidgetState>("/widget"),
  mintWidget: () => request<WidgetMinted>("/widget", { method: "PUT" }),
  removeWidget: () => request<void>("/widget", { method: "DELETE" }),
  glucoseNow: () => request<GlucoseNow>("/glucose/current"),
  glucoseCurve: (from: string, to: string, view: GlucoseView) =>
    request<GlucoseCurve>(`/glucose/readings?from=${encodeURIComponent(from)}&to=${encodeURIComponent(to)}&view=${view}`),
  glucoseStatistics: (days: number, view: GlucoseView) =>
    request<GlucoseStatistics>(`/glucose/statistics?days=${days}&view=${view}`),
  cyclePhases: () => request<CyclePhases>("/glucose/cycle"),
  cycleReminder: () => request<{ on: boolean }>("/cycle/reminder"),
  setCycleReminder: (on: boolean) => request<{ on: boolean }>("/cycle/reminder", json("PUT", { on })),
  // Logs in at LibreLinkUp before anything is kept, so it may take a while and is refused by code.
  linkGlucose: (account: LinkGlucose) => request<GlucoseLink>("/glucose/link", json("PUT", account), AS_LONG_AS_IT_TAKES),
  chooseGlucoseConnection: (patientId: string) =>
    request<GlucoseLink>("/glucose/link/connection", json("PUT", { patientId })),
  saveGlucoseSettings: (settings: GlucoseSettings, loaded: GlucoseSettings) =>
    request<GlucoseLink>("/glucose/settings", json("PUT", { ...settings, loaded })),
  unlinkGlucose: () => request<void>("/glucose/link", { method: "DELETE" }),
  dayNotes: () => request<DayNote[]>("/day-notes").then((days) => days.map(asDayNote)),
  // A day with nothing said is deleted; the server then answers with nothing. Always sends its
  // symptoms, if none an empty list: a save without them changes only the words (an older app's).
  setDayNote: (day: string, entry: DayEntry, loaded: DayEntry) =>
    request<DayNote | undefined>(`/day-notes/${day}`, json("PUT", { ...entry, loaded })).then((saved) =>
      saved ? asDayNote(saved) : emptyDay(day),
    ),

  foods: () => request<Food[]>("/foods"),
  createFood: (food: SaveFood, id?: string) => request<Food>(named("/foods", id), json("POST", food)),
  updateFood: (id: string, food: SaveFood, loaded: SaveFood) =>
    request<Food>(`/foods/${id}`, json("PUT", { ...food, loaded })),
  deleteFood: (id: string) => remove(`/foods/${id}`),
  recipes: () => request<Recipe[]>("/recipes"),
  createRecipe: (recipe: SaveRecipe, id?: string) => request<Recipe>(named("/recipes", id), json("POST", recipe)),
  updateRecipe: (id: string, recipe: SaveRecipe, loaded: SaveRecipe) =>
    request<Recipe>(`/recipes/${id}`, json("PUT", { ...recipe, loaded })),
  deleteRecipe: (id: string) => remove(`/recipes/${id}`),

  // Each time carries its offset in the phone's own zone, so the file reads like the clock on the wall.
  exportUrl: (table: ExportTable) =>
    withPerson(`/api/export/${table}.csv?tz=${encodeURIComponent(Intl.DateTimeFormat().resolvedOptions().timeZone)}`),
};
