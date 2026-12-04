import { afterEach, describe, expect, it, vi } from "vitest";
import { api, ApiError, setViewing, withPerson } from "./api";
import { errorMessage } from "./errors";
import { translator } from "./i18n";
import { firstViewed, hasNoLog, offered, rememberedViewed, rememberViewed, sessionOf, showsPicker } from "./viewing";
import { tabOf, visibleTabs } from "./tabs";
import type { SessionState } from "./types";

const ana = { userId: "ana", displayName: "Ana" };
const bea = { userId: "bea", displayName: "Bea" };
const reader = (usesSugary: boolean): SessionState =>
  sessionOf({ estimates: true, labels: true, person: "ana", usesSugary, people: usesSugary ? [ana, bea] : [bea] });

describe("the session an older server answers", () => {
  it("reads as somebody using Sugary with nobody else to look at", () => {
    const session = sessionOf({ estimates: true, labels: false, person: "ana" });

    expect(session.usesSugary).toBe(true);
    expect(session.people).toEqual([]);
    expect(showsPicker(session)).toBe(false);
    expect(firstViewed(session)).toBeNull();
  });
});

describe("the person picker", () => {
  it("is offered only when somebody else's log can be looked at", () => {
    expect(showsPicker(sessionOf({ estimates: true, labels: true, person: "ana", usesSugary: true, people: [ana] }))).toBe(false);
    expect(showsPicker(reader(true))).toBe(true);
  });

  it("offers a reader who uses Sugary her own log too, and opens on it", () => {
    expect(offered(reader(true)).map((p) => p.userId)).toEqual(["ana", "bea"]);
    expect(firstViewed(reader(true))).toBeNull();
  });

  it("opens a reader with no log of her own on the first person, and never offers her own", () => {
    const session = sessionOf({ estimates: true, labels: true, person: "ana", usesSugary: false, people: [ana, bea] });

    expect(offered(session).map((p) => p.userId)).toEqual(["bea"]);
    expect(firstViewed(session)).toBe("bea");
    expect(hasNoLog(session)).toBe(false);
  });

  it("finds no log at all for somebody who neither uses Sugary nor has anyone to look at", () => {
    expect(hasNoLog(sessionOf({ estimates: false, labels: false, person: "ana", usesSugary: false, people: [] }))).toBe(true);
  });
});

describe("the tabs while looking at somebody else's log", () => {
  it("are all but the Meal, Cycle only where hers: the pantry is the household's, the settings shown read only", () => {
    expect(visibleTabs(true, true)).toEqual(["log", "glucose", "cycle", "foods", "settings"]);
    expect(visibleTabs(false, true)).toEqual(["log", "glucose", "foods", "settings"]);
  });

  it("open on the Log for a tab not shown", () => {
    expect(tabOf("#meal", visibleTabs(true, true))).toBe("log");
    expect(tabOf("#settings", visibleTabs(true, true))).toBe("settings");
    expect(tabOf("#glucose", visibleTabs(true, true))).toBe("glucose");
  });
});

describe("whose log a request reads", () => {
  afterEach(() => {
    setViewing(null);
    vi.unstubAllGlobals();
  });

  it("names nobody while she looks at her own", () => {
    expect(withPerson("/api/meals?skip=0")).toBe("/api/meals?skip=0");
    expect(api.photoUrl("m1")).toBe("/api/meals/m1/photo");
  });

  it("names the person looked at on every address, the photo's and the export's too", () => {
    setViewing("bea");

    expect(withPerson("/api/meals?skip=0&take=50")).toBe("/api/meals?skip=0&take=50&person=bea");
    expect(withPerson("/api/periods")).toBe("/api/periods?person=bea");
    expect(api.photoUrl("m1")).toBe("/api/meals/m1/photo?person=bea");
    expect(api.exportUrl("meals")).toMatch(/^\/api\/export\/meals\.csv\?tz=[^&]+&person=bea$/);
  });

  // The pantry is the household's, whoever's log is open: it is asked, and changed, as nobody's.
  it("names nobody on the pantry's addresses", () => {
    setViewing("bea");

    expect(withPerson("/api/foods")).toBe("/api/foods");
    expect(withPerson("/api/foods/f1")).toBe("/api/foods/f1");
    expect(withPerson("/api/recipes/r1")).toBe("/api/recipes/r1");
    expect(withPerson("/api/products/8410")).toBe("/api/products/8410");
    expect(withPerson("/api/labels")).toBe("/api/labels");
    expect(withPerson("/api/food-estimates")).toBe("/api/food-estimates");
  });

  it("names the person looked at on a call through the app's own request", async () => {
    const asked: string[] = [];
    vi.stubGlobal("fetch", async (url: string) => {
      asked.push(url);
      return new Response("[]", { status: 200, headers: { "Content-Type": "application/json" } });
    });
    setViewing("bea person");

    await api.periods();
    await api.mealPhoto("m1").catch(() => {});

    expect(asked).toEqual(["/api/periods?person=bea%20person", "/api/meals/m1/photo?person=bea%20person"]);
  });
});

describe("a refusal of looking", () => {
  const en = translator("en");

  it("is said in her language for each code", () => {
    expect(errorMessage(new ApiError(403, "", "viewing-read-only"), en)).toBe(en("errorViewingReadOnly"));
    expect(errorMessage(new ApiError(403, "", "not-granted"), en)).toBe(en("errorNotGranted"));
    expect(errorMessage(new ApiError(403, "", "sugary-not-yours"), en)).toBe(en("errorSugaryNotYours"));
  });
});

describe("whose log a reload opens", () => {
  it("is the one she picked, when it is still offered", () => {
    expect(firstViewed(reader(true), "bea")).toBe("bea");
    expect(firstViewed(reader(false), "bea")).toBe("bea");
  });

  it("is her own when that is what she picked", () => {
    expect(firstViewed(reader(true), "ana")).toBeNull();
  });

  it("is the usual one when the pick is no longer offered", () => {
    expect(firstViewed(reader(true), "cris")).toBeNull();
    expect(firstViewed(reader(false), "ana")).toBe("bea");
  });

  // Kept for the tab: a reload on this phone, never somebody else signing in on it.
  it("is kept per signer", () => {
    const kept = new Map<string, string>();
    vi.stubGlobal("sessionStorage", {
      getItem: (key: string) => kept.get(key) ?? null,
      setItem: (key: string, value: string) => kept.set(key, value),
      removeItem: (key: string) => kept.delete(key),
    });
    rememberViewed("ana", "bea");
    expect(rememberedViewed("ana")).toBe("bea");
    expect(rememberedViewed("cris")).toBeNull();
    rememberViewed("ana", null);
    expect(rememberedViewed("ana")).toBeNull();
  });
});
