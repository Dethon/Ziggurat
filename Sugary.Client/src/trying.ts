import { useState, useSyncExternalStore } from "react";
import { openTries, type Tries, type TriesState } from "./tries";

// The tries of the card or screen that draws them, drawn again on every change.
export function useTries(): TriesState & Pick<Tries, "tap" | "say" | "unread"> {
  const [{ state, subscribe, ...does }] = useState(openTries);
  return { ...useSyncExternalStore(subscribe, state), ...does };
}
