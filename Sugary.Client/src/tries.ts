// What a card or a screen asks of the server with a tap and no sheet, and the notice it shows of it: one at a
// time, and why the last one failed until the next.
export interface TriesState {
  busy: boolean;
  error: string | null;
}

export interface Tries {
  state: () => TriesState;
  subscribe: (listener: () => void) => () => void;
  // The work answers what to say of it, or null once it is done. A tap while one is on its way does nothing:
  // the first is the one she sees answered.
  tap: (work: () => Promise<string | null>) => Promise<void>;
  // Anything else the notice says: a list that could not be read, or null once it was.
  say: (error: string | null) => void;
}

export function openTries(): Tries {
  const listeners = new Set<() => void>();
  let state: TriesState = { busy: false, error: null };

  function put(change: Partial<TriesState>) {
    state = { ...state, ...change };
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
      put({ busy: true, error: null });
      try {
        put({ error: await work() });
      } finally {
        put({ busy: false });
      }
    },
    say: (error) => put({ error }),
  };
}
