// What a card or a screen asks of the server with a tap and no sheet, and the notice it shows of it: one at a
// time, and why the last one failed until the next.
export interface TriesState {
  busy: boolean;
  // Why the last try failed; or else why the list it shows could not be read.
  error: string | null;
}

export interface Tries {
  state: () => TriesState;
  subscribe: (listener: () => void) => () => void;
  // The work answers what to say of it, or null once it is done. A tap while one is on its way does nothing:
  // the first is the one she sees answered.
  tap: (work: () => Promise<string | null>) => Promise<void>;
  // The same of what was tried without a tap here: from a sheet, or a toast.
  say: (error: string | null) => void;
  // Why its list could not be read, or null once it was: never in place of why a try failed, whose list may be
  // read again because it did.
  unread: (error: string | null) => void;
}

export function openTries(): Tries {
  const listeners = new Set<() => void>();
  let said: { busy: boolean; tried: string | null; unread: string | null } = { busy: false, tried: null, unread: null };
  let state: TriesState = { busy: false, error: null };

  function put(change: Partial<typeof said>) {
    said = { ...said, ...change };
    state = { busy: said.busy, error: said.tried ?? said.unread };
    listeners.forEach((listener) => listener());
  }

  return {
    state: () => state,
    subscribe: (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    tap: async (work) => {
      if (state.busy) {
        return;
      }
      put({ busy: true, tried: null });
      try {
        put({ tried: await work() });
      } finally {
        put({ busy: false });
      }
    },
    say: (tried) => put({ tried }),
    unread: (unread) => put({ unread }),
  };
}
