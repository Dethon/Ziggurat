// What a card or a screen asks of the server with no sheet, and the notice it shows of it: why the last one failed,
// until the next.
export interface TriesState {
  busy: boolean;
  // Why the last try failed; or else why the list it shows could not be read.
  error: string | null;
}

export interface Tries {
  state: () => TriesState;
  subscribe: (listener: () => void) => () => void;
  // What she confirmed or typed, always sent. The work answers what to say of it, or null once it is done.
  ask: (work: () => Promise<string | null>) => Promise<void>;
  // What one tap asks. A tap while anything is on its way does nothing: the first is the one she sees answered.
  tap: (work: () => Promise<string | null>) => Promise<void>;
  // Why something asked elsewhere failed, from a sheet or a toast; or null once it worked.
  say: (error: string | null) => void;
  // Why its list could not be read, or null once it was: never in place of why a try failed, whose list may be
  // read again because it did.
  unread: (error: string | null) => void;
}

export function openTries(): Tries {
  const listeners = new Set<() => void>();
  let said: { asking: number; tried: string | null; unread: string | null } = { asking: 0, tried: null, unread: null };
  let state: TriesState = { busy: false, error: null };

  function put(change: Partial<typeof said>) {
    said = { ...said, ...change };
    state = { busy: said.asking > 0, error: said.tried ?? said.unread };
    listeners.forEach((listener) => listener());
  }

  async function ask(work: () => Promise<string | null>) {
    put({ asking: said.asking + 1, tried: null });
    try {
      const why = await work();
      // One that worked takes nothing back that was said of another meanwhile.
      if (why !== null) {
        put({ tried: why });
      }
    } finally {
      put({ asking: said.asking - 1 });
    }
  }

  return {
    state: () => state,
    subscribe: (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    ask,
    tap: async (work) => {
      if (!state.busy) {
        await ask(work);
      }
    },
    say: (tried) => put({ tried }),
    unread: (unread) => put({ unread }),
  };
}
