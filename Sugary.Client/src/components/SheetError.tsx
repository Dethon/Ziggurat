import { useEffect, useRef } from "react";
import { Icon } from "./Icon";

// Why a sheet could not do what she asked. It stands at the end of the fields and Save is pinned under
// them, so it is brought into view: after a refusal every field above it may have changed too.
export function SheetError({ text }: { text: string | null }) {
  const said = useRef<HTMLParagraphElement>(null);
  // In braces: newer browsers answer a scroll with a promise, which React would take for its cleanup.
  useEffect(() => {
    said.current?.scrollIntoView({ block: "nearest" });
  }, [text]);
  return (
    text && (
      <p ref={said} className="notice notice-error" role="alert">
        <Icon name="alert" size={18} /> <span>{text}</span>
      </p>
    )
  );
}
