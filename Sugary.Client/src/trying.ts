import { useState, useSyncExternalStore } from "react";
import { openTries, type Tries, type TriesState } from "./tries";

// The tries of the card or screen that draws them, drawn again on every change.
export function useTries(): TriesState & Pick<Tries, "tap" | "say"> {
  const [{ state, subscribe, tap, say }] = useState(openTries);
  return { ...useSyncExternalStore(subscribe, state), tap, say };
}
