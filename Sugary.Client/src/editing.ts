import { useState, useSyncExternalStore } from "react";
import { openEdit, type Edit, type Editable, type EditState, type Opening } from "./edit";
import { useSettings } from "./settings";

// The edit a sheet holds from opening to closing, drawn again on every change of it. The first opening
// given is the one it keeps: a record read again later is handed over with `follow`.
export function useEdit<R, F extends object, B extends object>(
  editable: Editable<R, F, B>,
  opening: Opening<R, NoInfer<F>, B>,
): EditState<R, F> & Omit<Edit<R, F>, "state" | "subscribe"> {
  const { t } = useSettings();
  const [{ state, subscribe, ...does }] = useState(() => openEdit(editable, opening, t));
  return { ...useSyncExternalStore(subscribe, state), ...does };
}
