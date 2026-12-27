import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "./api";
import refusals from "./cases/refusals.json";
import { errorMessage, foodEstimateFailureMessage, labelFailureMessage, REFUSALS, type RefusalCode } from "./errors";
import { formatDayTime } from "./format";
import { translator } from "./i18n";

// The server's answer as ASP.NET writes a problem, read through the app's own request.
function answering(status: number, problem: Record<string, unknown>) {
  vi.stubGlobal("fetch", async () =>
    new Response(JSON.stringify({ title: "Unprocessable Entity", status, ...problem }), {
      status,
      headers: { "Content-Type": "application/problem+json" },
    }),
  );
}

async function readingFails(): Promise<unknown> {
  try {
    await api.readLabel(new Blob(["jpeg"], { type: "image/jpeg" }), "es");
  } catch (failure) {
    return failure;
  }
  throw new Error("the label was read");
}

describe("a label that could not be read", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  const es = translator("es");

  // The server words no reason of its own when the model gave none, so her Spanish screen does not
  // show an English sentence: the app says it in her language.
  it("says so in her language when no reason came", async () => {
    answering(422, { detail: "" });

    expect(labelFailureMessage(await readingFails(), es)).toBe("No he podido leer esa etiqueta.");
  });

  it("shows the model's reason as it came", async () => {
    answering(422, { detail: "Esto es un plato de paella, no una etiqueta." });

    expect(labelFailureMessage(await readingFails(), es)).toBe("Esto es un plato de paella, no una etiqueta.");
  });

  it("says a reading that never came back in her language, not the server's English", async () => {
    answering(502, { title: "Bad Gateway", detail: "The label reader is not connected right now." });

    expect(labelFailureMessage(await readingFails(), es)).toBe(es("labelNoAnswer"));
  });
});

describe("an estimate that took too long", () => {
  it("is told in her language, not the server's English", async () => {
    const { ApiError } = await import("./api");
    const { errorMessage } = await import("./errors");
    const failure = new ApiError(504, "The estimate took too long. Try again, or count this meal by hand.");
    expect(errorMessage(failure, translator("es"), "estimate")).toBe(translator("es")("errorTimeout"));
  });
});

describe("an answer the server could not read", () => {
  it("is told in her language for an estimate and for a label", async () => {
    const { ApiError } = await import("./api");
    const { errorMessage, labelFailureMessage } = await import("./errors");
    const es = translator("es");
    expect(errorMessage(new ApiError(502, "The model returned no answer."), es, "estimate")).toBe(es("errorUnreadable"));
    expect(labelFailureMessage(new ApiError(502, ""), es)).toBe(es("labelNoAnswer"));
  });
});

// Every request asks who may use Sugary first, so while that cannot be told any of them comes back as a 503 with a
// code of its own: nothing to do with the model, and over by the next try.
describe("a household that could not be read just now", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it.each(["en", "es"] as const)("is to be tried again in a moment, in %s", async (language) => {
    const { errorMessage } = await import("./errors");
    const t = translator(language);
    answering(503, { detail: "Your household could not be read just now.", code: "accounts-unavailable" });

    expect(labelFailureMessage(await readingFails(), t)).toBe(t("errorHouseholdUnreadable"));
    expect(errorMessage(await readingFails(), t, "save")).toBe(t("errorHouseholdUnreadable"));
    expect(t("errorHouseholdUnreadable")).not.toBe(t("errorNotConfigured"));
  });

  it("is not a model nobody set up", async () => {
    const { ApiError } = await import("./api");
    const { errorMessage } = await import("./errors");
    const en = translator("en");
    expect(errorMessage(new ApiError(503, "No model is set up."), en, "estimate")).toBe(en("errorNotConfigured"));
  });
});

// A turn the agent refused for the household comes back as 403 with the refusal's code: Sugary turned
// off, the household's key refused or out of credit. Each is said in her language and names who can
// fix it, for an estimate and a label alike; a code the app does not know is the generic failure.
describe("a refusal for the household", () => {
  it.each([
    ["sugary-off", "refusalSugaryOff"],
    ["key-refused", "refusalKeyRefused"],
    ["out-of-credit", "refusalOutOfCredit"],
    ["plan-limit", "refusalPlanLimit"],
    ["plan-refused", "refusalPlanRefused"],
    ["without-key", "refusalWithoutKey"],
    ["disabled", "refusalDisabled"],
  ] as const)("%s is said as %s", async (code, key) => {
    const { ApiError } = await import("./api");
    const { errorMessage, labelFailureMessage } = await import("./errors");
    const es = translator("es");
    expect(errorMessage(new ApiError(403, code), es, "estimate")).toBe(es(key));
    expect(labelFailureMessage(new ApiError(403, code), es)).toBe(es(key));
  });

  it("is the generic failure for a code the app does not know", async () => {
    const { ApiError } = await import("./api");
    const { errorMessage } = await import("./errors");
    const en = translator("en");
    expect(errorMessage(new ApiError(403, "something-new"), en, "estimate")).toBe(en("errorGeneric"));
  });
});

// The server answers a record it refuses with a code and its facts, and says why in English: her screen says it from
// the code. The cases are the server's own codes, each with the facts it comes with (RefusalCodeTests).
describe("a refusal the server gave a code", () => {
  const codes = Object.keys(refusals) as RefusalCode[];
  const languages = ["en", "es"] as const;

  async function refused(code: RefusalCode, facts: Record<string, unknown> = refusals[code]) {
    answering(400, { detail: "Said in English.", code, ...facts });
    return api.createPeriod({ start: "2026-11-05", end: null }).catch((failure: unknown) => failure);
  }

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it("has words for every code the server can answer", () => {
    expect(Object.keys(REFUSALS).toSorted()).toEqual(codes.toSorted());
  });

  it.each(languages.flatMap((language) => codes.map((code) => [code, language] as const)))(
    "%s is said whole in %s, never the server's English",
    async (code, language) => {
      const said = errorMessage(await refused(code), translator(language), "save");
      expect(said).not.toMatch(/[{}]|Said in English/);
    },
  );

  // Each asks something else of her: a session to stop, a meal to choose again, the weight of that day to change.
  it.each(languages)("says each way her log changed meanwhile in a sentence of its own, in %s", async (language) => {
    const t = translator(language);
    const changed: RefusalCode[] = [
      "session-running", "meal-gone", "day-taken", "ingredient-gone", "pen-not-newer", "pen-after-replacement",
      "period-overlaps", "period-still-open", "food-in-use",
    ];
    const said = await Promise.all(changed.map(async (code) => errorMessage(await refused(code), t, "save")));
    expect(new Set([...said, t("errorNotSaved"), t("errorGeneric")]).size).toBe(changed.length + 2);
  });

  it("says a time as the phone's clock has it, and a day as her calendar does", async () => {
    const since = "2026-11-05T17:20:37+00:00";
    expect(errorMessage(await refused("session-running", { since }), translator("es"), "save")).toContain(formatDayTime(since, "es"));

    const thisYear = new Date().getFullYear();
    expect(errorMessage(await refused("day-taken", { on: `${thisYear}-11-05` }), translator("en"), "save")).toMatch(/ 5 Nov:/);
    expect(errorMessage(await refused("day-taken", { on: `${thisYear - 1}-11-05` }), translator("en"), "save")).toContain(`5 Nov ${thisYear - 1}`);
  });

  it("is said by its status when the app does not know its code", async () => {
    answering(400, { detail: "Said in English.", code: "something-new" });
    const failure = await api.createPeriod({ start: "2026-11-05", end: null }).catch((failure: unknown) => failure);
    expect(errorMessage(failure, translator("es"), "save")).toBe(translator("es")("errorNotSaved"));
  });
});

async function estimatingFails(): Promise<unknown> {
  try {
    await api.estimateFood({ photos: [], clip: null, description: "paella, pan y flan", language: "es" });
  } catch (failure) {
    return failure;
  }
  throw new Error("the food was estimated");
}

describe("a pantry food the model could not tell", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  const es = translator("es");

  it("shows the model's reason as it came", async () => {
    answering(422, { detail: "Eso es una comida entera, no un alimento." });

    expect(foodEstimateFailureMessage(await estimatingFails(), es)).toBe("Eso es una comida entera, no un alimento.");
  });

  it("says so in her language when no reason came", async () => {
    answering(422, { detail: "" });

    expect(foodEstimateFailureMessage(await estimatingFails(), es)).toBe(es("foodEstimateNotUnderstood"));
  });

  it("says a refused photo or clip, and an estimate that never came, in a food's words", async () => {
    answering(400, { title: "Bad Request", detail: "Photos must be JPEG, PNG or WebP." });
    expect(foodEstimateFailureMessage(await estimatingFails(), es)).toBe(es("foodEstimateMediaRefused"));

    answering(502, { title: "Bad Gateway", detail: "" });
    expect(foodEstimateFailureMessage(await estimatingFails(), es)).toBe(es("foodEstimateNoAnswer"));
  });
});
