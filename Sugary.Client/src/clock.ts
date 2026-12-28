import { useEffect, useState } from "react";

export const MINUTE = 60_000;

// Reads again what is on screen once the app comes back to it, or the phone to its signal: left open overnight, it
// shows a log another phone has added to since.
export function useReturn(readAgain: () => unknown): void {
  useEffect(() => {
    const shown = () => document.visibilityState === "visible" && void readAgain();
    document.addEventListener("visibilitychange", shown);
    window.addEventListener("online", shown);
    return () => {
      document.removeEventListener("visibilitychange", shown);
      window.removeEventListener("online", shown);
    };
  }, [readAgain]);
}

// The time, read again every minute and whenever the app comes back to the screen, so what depends
// on it (a meal crossing the two hours after which its outcome is asked) shows up without a reload.
export function useMinute(): number {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    const tick = () => setNow(Date.now());
    const timer = window.setInterval(tick, MINUTE);
    const shown = () => document.visibilityState === "visible" && tick();
    document.addEventListener("visibilitychange", shown);
    return () => {
      window.clearInterval(timer);
      document.removeEventListener("visibilitychange", shown);
    };
  }, []);
  return now;
}
