import { describe, expect, it } from "vitest";
import { fromEstimate, manualItem, scaled, withGrams } from "./carbs";
import { clarifications, counted, draftFor, draftOnceKnown, editFact, emptyDraft, keptDraft, reduce, type Draft } from "./draft";
import type { MealEstimate } from "./types";

const estimate = (names: string[], questions: string[] = []): MealEstimate => ({
  items: names.map((name) => ({
    name,
    portion: "some",
    grams: { low: 100, best: 150, high: 200 },
    carbsPer100g: 20,
    carbs: { low: 20, best: 30, high: 40 },
    confidence: "medium",
    note: null,
  })),
  total: { low: 20 * names.length, best: 30 * names.length, high: 40 * names.length },
  questions: questions.map((text) => ({ text, options: ["Yes", "No"] })),
  notes: [],
  conversationId: "c1",
});

const estimated = (draft: Draft, names: string[], questions: string[] = []) =>
  reduce(draft, { type: "estimated", estimate: estimate(names, questions) });

describe("draft", () => {
  it("replaces the model's items on a new estimate but keeps the person's own", () => {
    let draft = estimated(emptyDraft, ["rice", "bread"]);
    draft = reduce(draft, { type: "add", item: manualItem("yoghurt", 12) });
    draft = estimated(draft, ["rice"]);

    expect(draft.items.map((i) => i.name)).toEqual(["rice", "yoghurt"]);
  });

  it("remembers the first estimate through later ones", () => {
    let draft = estimated(emptyDraft, ["rice", "bread"]);
    draft = estimated(draft, ["rice"]);

    expect(draft.firstEstimate).toEqual({ low: 40, best: 60, high: 80 });
    expect(reduce(draft, { type: "reset" }).firstEstimate).toBeNull();
  });

  it("does not ask again what was already answered", () => {
    let draft = estimated(emptyDraft, ["cola"], ["Is the cola sugar-free?"]);
    draft = reduce(draft, { type: "answer", question: "Is the cola sugar-free?", answer: "Yes" });
    draft = estimated(draft, ["cola"], ["Is the cola sugar-free?", "Did you share the dish?"]);

    expect(draft.questions.map((q) => q.text)).toEqual(["Did you share the dish?"]);
  });

  it("turns answers, edits, removals and free text into facts for the next estimate", () => {
    let draft = estimated(emptyDraft, ["rice", "bread"], ["Sugar-free?"]);
    draft = reduce(draft, { type: "answer", question: "Sugar-free?", answer: "Yes" });
    draft = reduce(draft, { type: "replace", item: withGrams(draft.items[0], 120) });
    draft = reduce(draft, { type: "remove", id: draft.items[1].id });
    draft = reduce(draft, { type: "correct", text: "the sauce was tomato" });

    expect(clarifications(draft)).toBe(
      [
        "Q: Sugar-free?\nA: Yes",
        'Correction: "rice" weighs 120 g.',
        'Correction: the person is not eating "bread".',
        "Correction: the sauce was tomato",
      ].join("\n"),
    );
  });

  it("tells the model what the person added themselves, so a photo of it is not counted twice", () => {
    let draft = reduce(emptyDraft, { type: "add", item: { ...manualItem("Pan de molde", 29.4), portion: "64 g" } });
    draft = reduce(draft, { type: "add", item: manualItem("yoghurt", 12) });
    draft = estimated(draft, ["rice"]);

    expect(counted(draft)).toBe("- Pan de molde, 64 g: 29 g of carbs\n- yoghurt: 12 g of carbs");
    expect(counted(estimated(emptyDraft, ["rice"]))).toBe("");
  });

  it("does not report removing a hand-added item to the model", () => {
    let draft = reduce(emptyDraft, { type: "add", item: manualItem("yoghurt", 12) });
    draft = reduce(draft, { type: "remove", id: draft.items[0].id });

    expect(clarifications(draft)).toBe("");
  });

  // The units recorded with a meal are only ever ones she typed: never the carbs, never a past dose.
  // Saved with the answer lost on the way, the meal may be in her log already: whatever is changed in it, and
  // whether or not the app is opened again first, it is sent as the same one.
  it("keeps the name it was first sent under, until the next meal", () => {
    let draft = reduce(estimated(emptyDraft, ["rice"]), { type: "sent", id: "meal-1" });
    draft = reduce(draft, { type: "add", item: manualItem("yoghurt", 12) });
    draft = draftFor(keptDraft("ana", draft), "ana");
    expect(reduce(draft, { type: "sent", id: "meal-2" }).id).toBe("meal-1");
    expect(reduce(reduce(draft, { type: "reset" }), { type: "sent", id: "meal-2" }).id).toBe("meal-2");
  });

  it("starts every meal with no insulin and clears it on reset", () => {
    expect(emptyDraft.insulin).toBe("");
    let draft = reduce(emptyDraft, { type: "insulin", text: "4,5" });
    expect(draft.insulin).toBe("4,5");
    draft = reduce(draft, { type: "reset" });
    expect(draft.insulin).toBe("");
  });

  it("never fills the insulin from an estimate or a food added", () => {
    let draft = estimated(emptyDraft, ["rice", "bread"]);
    draft = reduce(draft, { type: "add", item: manualItem("yoghurt", 12) });
    draft = estimated(draft, ["rice"]);
    expect(draft.insulin).toBe("");
  });
});

describe("a share she took of an estimated food", () => {
  const paella = fromEstimate({
    name: "paella",
    portion: "a plate",
    grams: { low: 200, best: 300, high: 400 },
    carbsPer100g: 20,
    carbs: { low: 40, best: 60, high: 80 },
    confidence: "medium",
    note: null,
  });

  it("is told as her amount with the range still around it, not as a weighing", () => {
    expect(editFact(scaled(paella, 0.5))).toBe('Correction: the person is having about 150 g of "paella" (20–40 g of carbs).');
  });

  it("leaves a weight she typed told as a weighing", () => {
    expect(editFact(withGrams(paella, 150))).toBe('Correction: "paella" weighs 150 g.');
  });
});

// A phone signed in as one person after another: Eva described a meal and left it unsaved, then the
// phone was signed in as Dani, who was shown Eva's words (and would have been her meal's thumbnail
// and the insulin she typed). A draft is its person's: it names them, and anyone else finds none.
describe("a draft left on the phone", () => {
  const evas: Draft = { ...emptyDraft, description: "Eva: tarta a escondidas", insulin: "4" };

  it("is its person's again when they come back", () => {
    expect(draftFor(keptDraft("eva", evas), "eva")).toEqual(evas);
  });

  it("is nobody else's", () => {
    expect(draftFor(keptDraft("eva", evas), "dani")).toEqual(emptyDraft);
  });

  // One from before drafts named their person cannot say whose it is.
  it("from before drafts named a person is nobody's", () => {
    expect(draftFor(evas, "dani")).toEqual(emptyDraft);
  });

  // Offline at launch nobody is known: nothing is shown, and what is kept stays for its person.
  it("is shown to nobody while who is signed in is unknown", () => {
    expect(draftFor(keptDraft("eva", evas), null)).toEqual(emptyDraft);
  });

  it("comes back once she is known, unless she has begun another by then", () => {
    expect(draftOnceKnown(keptDraft("eva", evas), "eva", { ...emptyDraft })).toEqual(evas);
    expect(draftOnceKnown(keptDraft("eva", evas), "dani", { ...emptyDraft })).toEqual(emptyDraft);
    const begun = reduce(emptyDraft, { type: "describe", description: "Eva: sopa" });
    expect(draftOnceKnown(keptDraft("eva", evas), "eva", begun)).toEqual(begun);
  });
});
