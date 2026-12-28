import { useEffect, useReducer, useRef } from "react";
import { formatGrams, fromEstimate, isRange } from "./carbs";
import { load, store } from "./settings";
import type { DraftItem, Interval, MealEstimate, Question } from "./types";

export interface Draft {
  items: DraftItem[];
  questions: Question[];
  answers: Record<string, string>;
  corrections: string[];
  removed: string[];
  notes: string[];
  description: string;
  thumbnail: string | null;
  // The model's total before any answer or correction, logged with the meal so its accuracy
  // can be judged later.
  firstEstimate: Interval | null;
  // Whether an estimate has been made, so an empty result can be told from a fresh start.
  estimated: boolean;
  // The conversation the latest estimate was made on, which her answers continue. A draft stored
  // before conversations existed has none, and its next estimate starts one.
  conversation?: string | null;
  // The rapid insulin she took for this meal, as she typed it. Only ever what she typed: nothing
  // here fills it, and every new meal starts without it. A draft stored before it existed has none.
  insulin?: string;
  // What the meal was first sent under, once it was: the server keeps one meal by a name, so one sent again after
  // its answer was lost is never a second.
  id?: string;
}

export const emptyDraft: Draft = {
  items: [],
  questions: [],
  answers: {},
  corrections: [],
  removed: [],
  notes: [],
  description: "",
  thumbnail: null,
  firstEstimate: null,
  estimated: false,
  conversation: null,
  insulin: "",
};

export type DraftAction =
  | { type: "describe"; description: string }
  | { type: "thumbnail"; thumbnail: string | null }
  | { type: "estimated"; estimate: MealEstimate }
  | { type: "answer"; question: string; answer: string }
  | { type: "correct"; text: string }
  | { type: "add"; item: DraftItem }
  | { type: "replace"; item: DraftItem }
  | { type: "remove"; id: string }
  | { type: "insulin"; text: string }
  | { type: "sent"; id: string }
  | { type: "kept"; draft: Draft }
  | { type: "reset" };

export function reduce(draft: Draft, action: DraftAction): Draft {
  switch (action.type) {
    case "describe":
      return { ...draft, description: action.description };
    case "thumbnail":
      return { ...draft, thumbnail: action.thumbnail };
    case "estimated":
      return {
        ...draft,
        // A new estimate replaces the model's items only; what came from a label, a barcode
        // or the person's own entry is not the model's to change.
        items: [...action.estimate.items.map(fromEstimate), ...draft.items.filter((i) => i.source !== "estimate")],
        questions: action.estimate.questions.filter((q) => !(q.text in draft.answers)),
        notes: action.estimate.notes,
        firstEstimate: draft.firstEstimate ?? action.estimate.total,
        estimated: true,
        conversation: action.estimate.conversationId,
      };
    case "answer":
      return { ...draft, answers: { ...draft.answers, [action.question]: action.answer } };
    case "correct":
      return { ...draft, corrections: [...draft.corrections, action.text] };
    case "add":
      return { ...draft, items: [...draft.items, action.item] };
    case "replace":
      return { ...draft, items: draft.items.map((i) => (i.id === action.item.id ? action.item : i)) };
    case "remove": {
      const item = draft.items.find((i) => i.id === action.id);
      return {
        ...draft,
        items: draft.items.filter((i) => i.id !== action.id),
        removed: item?.source === "estimate" ? [...draft.removed, item.name] : draft.removed,
      };
    }
    case "insulin":
      return { ...draft, insulin: action.text };
    case "sent":
      return { ...draft, id: draft.id ?? action.id };
    case "kept":
      return action.draft;
    case "reset":
      return emptyDraft;
  }
}

// An amount she set on an estimated food, as the fact the model is told. A share she took keeps
// its range, and is told with it.
export function editFact(item: DraftItem): string {
  const range = `${formatGrams(item.carbsLow)}–${formatGrams(item.carbsHigh)} g of carbs`;
  if (isRange({ low: item.carbsLow, best: item.carbs, high: item.carbsHigh })) {
    return item.grams !== null
      ? `Correction: the person is having about ${formatGrams(item.grams)} g of "${item.name}" (${range}).`
      : `Correction: the person is having about ${formatGrams(item.carbs)} g of carbs of "${item.name}" (${range}).`;
  }
  return item.grams !== null
    ? `Correction: "${item.name}" weighs ${formatGrams(item.grams)} g.`
    : `Correction: "${item.name}" has ${formatGrams(item.carbs)} g of carbs.`;
}

export const answerLines = (answers: Record<string, string>) =>
  Object.entries(answers).map(([question, answer]) => `Q: ${question}\nA: ${answer}`);

// Everything the person has told us since the first estimate, phrased as facts for the model
// so that asking again builds on their corrections instead of undoing them.
export function clarifications(draft: Draft): string {
  const edits = draft.items.filter((item) => item.source === "estimate" && item.edited).map(editFact);
  return [
    ...answerLines(draft.answers),
    ...edits,
    ...draft.removed.map((name) => `Correction: the person is not eating "${name}".`),
    ...draft.corrections.map((text) => `Correction: ${text}`),
  ].join("\n");
}

// What the person added themselves, from a label, a barcode, their own foods or by hand. The
// model is told so that a photo showing the same food does not count it a second time.
export function counted(draft: Draft): string {
  return countedLines(draft.items.filter((item) => item.source !== "estimate"));
}

export const countedLines = (items: readonly DraftItem[]) =>
  items.map((item) => `- ${[item.name, item.portion].filter(Boolean).join(", ")}: ${formatGrams(item.carbs)} g of carbs`).join("\n");

const STORAGE_KEY = "sugary.draft";

export const keptDraft = (person: string, draft: Draft) => ({ person, draft });

// A meal she has not saved yet — her words, a photo's thumbnail, the insulin she typed — is hers:
// a phone signed in as somebody else after her finds none, and one from before drafts named their
// person is nobody's. Nobody known (offline at launch) is shown nothing.
export function draftFor(kept: unknown, person: string | null): Draft {
  const own = kept as { person?: unknown; draft?: Partial<Draft> } | null;
  return person !== null && own?.person === person && own.draft ? { ...emptyDraft, ...own.draft } : emptyDraft;
}

// Who is signed in, answered after the app had opened without knowing: her meal is back, unless she has begun
// another by then, which is the one she sees.
export const draftOnceKnown = (kept: unknown, person: string, onScreen: Draft): Draft =>
  JSON.stringify(onScreen) === JSON.stringify(emptyDraft) ? draftFor(kept, person) : onScreen;

function readKept(person: string | null): unknown {
  const kept = load<Record<string, unknown>>(STORAGE_KEY, {});
  // Somebody else's is taken off the phone rather than left beside hers.
  if (person !== null && kept.person !== person) {
    store(STORAGE_KEY, {});
  }
  return kept;
}

export function useDraft(person: string | null) {
  const [draft, dispatch] = useReducer(reduce, person, (who) => draftFor(readKept(who), who));
  const known = useRef(person);
  useEffect(() => {
    if (person === null) {
      return;
    }
    if (known.current === null) {
      known.current = person;
      const hers = draftOnceKnown(readKept(person), person, draft);
      if (hers !== draft) {
        // Kept again once it is the one on screen, never the empty one in its place.
        dispatch({ type: "kept", draft: hers });
        return;
      }
    }
    store(STORAGE_KEY, keptDraft(person, draft));
  }, [draft, person]);
  return [draft, dispatch] as const;
}
