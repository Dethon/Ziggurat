// The readings of one list a screen shows, asked for again whenever something may have changed it. They can answer
// out of order, and after what they were asked about: a dose saved while the log was on its way is not in it.
export interface Reads {
  // Shown, or said to have failed, as it is now: a reading that another one follows is dropped, and one overtaken
  // by a change is asked for again.
  read: <T>(ask: () => Promise<T>, show: (read: T) => void, failed: (failure: unknown) => void) => Promise<void>;
  // Something was saved or deleted, and put on the list or taken off it here.
  changed: () => void;
}

export function openReads(): Reads {
  let reading = 0;
  let changes = 0;
  return {
    read: async (ask, show, failed) => {
      const mine = ++reading;
      for (;;) {
        const before = changes;
        const answer = await ask().then(
          (read) => () => show(read),
          (failure: unknown) => () => failed(failure),
        );
        if (mine !== reading) {
          return;
        }
        if (before === changes) {
          return answer();
        }
      }
    },
    changed: () => {
      changes += 1;
    },
  };
}
