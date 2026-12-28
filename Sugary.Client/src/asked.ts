export const AGAIN_MS = 5_000;

// Asks until it is answered, saying each time that it was not. Answers how to stop, once it is no longer wanted.
export function askUntilAnswered<T>(ask: () => Promise<T>, answered: (answer: T) => void, failed: () => void): () => void {
  let wanted = true;
  let again: ReturnType<typeof setTimeout> | undefined;
  function next() {
    void ask().then(
      (answer) => {
        if (wanted) {
          answered(answer);
        }
      },
      () => {
        if (wanted) {
          failed();
          again = setTimeout(next, AGAIN_MS);
        }
      },
    );
  }
  next();
  return () => {
    wanted = false;
    clearTimeout(again);
  };
}
