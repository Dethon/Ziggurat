import { ApiError } from "./api";
import { errorMessage, logChanged } from "./errors";
import type { Translate } from "./i18n";

// One edit of a record of hers, from the sheet that opens on it to the server's answer. Somebody else,
// or her other phone, may save the same record meanwhile, so a save says what the edit opened with
// beside what it has now, and the server lays only what changed here over the record as it is (its
// StaleEdits). Where both changed the same field nothing is saved: the refusal brings the record as it
// is now, and the edit goes on from that one, what was typed over the old one dropped (user's decision).

// A record as a save sends it.
export interface Saveable<R, B extends object> {
  // Exactly as recorded.
  recorded: (record: R) => B;
  update: (record: R, body: B, loaded: B) => Promise<R>;
}

// A record as a sheet shows it.
export interface Editable<R, F extends object, B extends object> extends Saveable<R, B> {
  // In the sheet's own terms: a time to the minute, a number as it is typed.
  shown: (record: R) => F;
  // What the fields say, as a save sends it. A field that says nothing yet, or no number, is the
  // sheet's to say and to hold the save for.
  read: (fields: F, record: R | null) => B;
}

// A record of hers, opened with a change already in it or as it is; or a new one, and how it is made: under one
// name for as long as the sheet is open, so one whose answer was lost is not made twice when she saves again.
export type Opening<R, F extends object, B extends object> =
  | { record: R; over?: Partial<F> }
  | { blank: F; create: (body: B, id: string) => Promise<R> };

// The screen behind an edit, whose list says what her log did meanwhile.
export interface Behind<R> {
  // Somebody changed the record elsewhere, or deleted it (null).
  elsewhere: (now: R | null, was: R) => void;
  // Refused over something the list does not show yet: a walk already going, a meal deleted. It is read again, so
  // what is in the way is there to see; she is told why without waiting for it.
  reread: (refused: unknown) => void;
}

// What is done once the server has answered.
export interface After<R> extends Behind<R> {
  saved: (record: R) => void;
  // Any other failure, in the sheet's own words. Without it, a save's.
  said?: (failure: unknown) => string;
}

// The same for what is asked of no record: a food deleted, a walk started.
export type Asked<T> = Pick<After<T>, "saved" | "said"> & Partial<Pick<After<T>, "reread">>;

export interface EditState<R, F extends object> {
  // The record this edit is of: as it opened, or as the server last answered it. Null until a new one is saved.
  record: R | null;
  fields: F;
  // Whether the fields say something else than they did as shown.
  changed: boolean;
  // Whether a save would change anything. Whether the fields can be saved at all is the sheet's to add.
  canSave: boolean;
  busy: boolean;
  // Deleted elsewhere: nothing is left to save or delete, and saving would bring it back.
  gone: boolean;
  error: string | null;
}

export interface Edit<R, F extends object> {
  state: () => EditState<R, F>;
  subscribe: (listener: () => void) => () => void;
  set: (change: Partial<F> | ((now: F) => Partial<F>)) => void;
  save: (after: After<R>) => Promise<void>;
  // Anything else the sheet asks of the server: waited for, and its failure said, as a save's is.
  run: <T>(work: () => Promise<T>, after: Asked<T>) => Promise<void>;
  // The record read again under a sheet still open: shown, with no word said, if it says something else now.
  follow: (record: R) => void;
}

const same = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);

export function openEdit<R, F extends object, B extends object>(
  editable: Editable<R, F, B>,
  opening: Opening<R, NoInfer<F>, B>,
  t: Translate,
): Edit<R, F> {
  const listeners = new Set<() => void>();
  const id = crypto.randomUUID();
  const opened = "record" in opening ? opening.record : null;
  // The fields before anything was changed in them.
  let shown = "record" in opening ? editable.shown(opening.record) : opening.blank;
  // Whether what is said is of a log that had changed: about the fields as they were sent, and no longer once
  // one of them is another.
  let overLog = false;
  let state = stateOf({
    record: opened,
    fields: "record" in opening ? { ...shown, ...opening.over } : shown,
    busy: false,
    gone: false,
    error: null,
  });

  function stateOf(held: Omit<EditState<R, F>, "changed" | "canSave">): EditState<R, F> {
    const changed = !same(editable.read(held.fields, held.record), editable.read(shown, held.record));
    return { ...held, changed, canSave: !held.busy && !held.gone && (held.record === null || changed) };
  }

  function put(change: Partial<EditState<R, F>>) {
    state = stateOf({ ...state, ...change });
    listeners.forEach((listener) => listener());
  }

  function take(record: R) {
    shown = editable.shown(record);
    put({ record, fields: shown });
  }

  // A sheet shows a field in its own terms, so even one nobody touched would go out different from the
  // record, be taken for a change, and another phone's change to it for a clash. Each field left as it
  // was shown goes out as recorded.
  function changedOver(record: R): B {
    const recorded = editable.recorded(record);
    const [before, now] = [editable.read(shown, record), editable.read(state.fields, record)];
    return Object.fromEntries(
      (Object.keys(now) as (keyof B)[]).map((key) => [key, same(before[key], now[key]) ? recorded[key] : now[key]]),
    ) as B;
  }

  function sending(): Promise<R> {
    if (state.record !== null) {
      return editable.update(state.record, changedOver(state.record), editable.recorded(state.record));
    }
    return (opening as { create: (body: B, id: string) => Promise<R> }).create(editable.read(state.fields, null), id);
  }

  async function waitedFor<T>(sent: Promise<T>, was: T | null, after: After<T>) {
    overLog = false;
    put({ busy: true, error: null });
    const error = await answered(sent, was, t, {
      ...after,
      reread: (refused) => {
        after.reread(refused);
        overLog = true;
      },
    });
    put({ busy: false, error });
  }

  return {
    state: () => state,
    subscribe: (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    set: (change) =>
      put({
        fields: { ...state.fields, ...(typeof change === "function" ? change(state.fields) : change) },
        error: overLog ? null : state.error,
      }),
    save: async (after) => {
      if (!state.canSave) {
        return;
      }
      const [was, sent] = [state.record, sending()];
      await waitedFor(sent, was, {
        ...after,
        saved: (record) => {
          take(record);
          after.saved(record);
        },
        elsewhere: (now, was) => {
          if (now === null) {
            put({ gone: true });
          } else {
            take(now);
          }
          after.elsewhere(now, was);
        },
      });
    },
    run: (work, after) => waitedFor(work(), null, ofNoRecord(after)),
    follow: (record) => {
      // A save on its way is answered with something newer than whatever was read beside it.
      if (state.record !== null && !state.busy && !same(editable.recorded(record), editable.recorded(state.record))) {
        take(record);
      }
    },
  };
}

// A change made with one tap and no sheet: the record with that alone changed, saved at once. What to
// say of it, or null once it is saved.
export function changeNow<R, B extends object>(
  saveable: Saveable<R, B>,
  record: R,
  change: Partial<B>,
  t: Translate,
  after: After<R>,
): Promise<string | null> {
  const recorded = saveable.recorded(record);
  return answered(saveable.update(record, { ...recorded, ...change }, recorded), record, t, after);
}

// Anything else asked with one tap and no sheet: a walk started, the next pen, a record put back. What to say
// of it, or null once it is done.
export function askNow<T>(sent: Promise<T>, t: Translate, after: Asked<T>): Promise<string | null> {
  return answered(sent, null, t, ofNoRecord(after));
}

const ofNoRecord = <T>(after: Asked<T>): After<T> => ({ reread: () => {}, ...after, elsewhere: () => {} });

// The one reading of what the server answers a save. `was` is the record it was over; null for a new one.
async function answered<R>(
  sent: Promise<R>,
  was: R | null,
  t: Translate,
  { saved, elsewhere, reread, said = (failure) => errorMessage(failure, t, "save") }: After<R>,
): Promise<string | null> {
  let kept: R;
  try {
    kept = await sent;
  } catch (failure) {
    if (was !== null && failure instanceof ApiError && failure.status === 409 && failure.current !== null) {
      elsewhere(failure.current as R, was);
      return t("errorChangedElsewhere");
    }
    if (was !== null && failure instanceof ApiError && failure.status === 404) {
      elsewhere(null, was);
      return t("errorDeletedElsewhere");
    }
    if (logChanged(failure)) {
      reread(failure);
    }
    return said(failure);
  }
  saved(kept);
  return null;
}
