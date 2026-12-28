import { ApiError } from "./api";

export const AGAIN_MS = 5_000;

// Signed out, suspended, or not hers to ask: the page is on its way elsewhere (App), and asking again would set it out anew.
const isRefused = (failure: unknown) => failure instanceof ApiError && (failure.status === 401 || failure.status === 403);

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
      (failure: unknown) => {
        if (wanted) {
          failed();
          again = isRefused(failure) ? undefined : setTimeout(next, AGAIN_MS);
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
