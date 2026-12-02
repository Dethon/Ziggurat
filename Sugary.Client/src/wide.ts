import { useSyncExternalStore } from "react";

// A desktop: the tabs become a rail and a screen's panes sit side by side. The same literal opens
// styles.css's "A desktop".
export const DESKTOP = "(min-width: 64rem)";

// A window wide enough to set the meal beside the log (tabs.ts, fuses). The same literal opens
// styles.css's "A wide window": a media query reads no custom property, and the rail's entries and the
// page's columns must change together.
export const WIDE = "(min-width: 90rem)";

// One subscription per query, so a render never subscribes again.
const subscriptions = new Map<string, (changed: () => void) => () => void>();

function subscribeTo(query: string): (changed: () => void) => () => void {
  let subscribe = subscriptions.get(query);
  if (!subscribe) {
    subscribe = (changed) => {
      const list = matchMedia(query);
      list.addEventListener("change", changed);
      return () => list.removeEventListener("change", changed);
    };
    subscriptions.set(query, subscribe);
  }
  return subscribe;
}

function useMatching(query: string): boolean {
  return useSyncExternalStore(subscribeTo(query), () => matchMedia(query).matches);
}

export const useWide = (): boolean => useMatching(WIDE);

export const useDesktop = (): boolean => useMatching(DESKTOP);
