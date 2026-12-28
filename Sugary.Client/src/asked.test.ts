import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { AGAIN_MS, askUntilAnswered } from "./asked";

beforeEach(() => {
  vi.useFakeTimers();
});

afterEach(() => {
  vi.useRealTimers();
});

// One failed request as the app opened decided what it showed until it was opened again: no estimates, no labels.
describe("what the app opens on", () => {
  it("is asked for again until it is answered, and then no more", async () => {
    const ask = vi.fn().mockRejectedValueOnce("no signal").mockRejectedValueOnce("no signal").mockResolvedValue("answer");
    const [answered, failed] = [vi.fn(), vi.fn()];
    askUntilAnswered(ask, answered, failed);

    await vi.advanceTimersByTimeAsync(0);
    expect([answered.mock.calls, failed.mock.calls.length]).toEqual([[], 1]);
    await vi.advanceTimersByTimeAsync(AGAIN_MS * 10);

    expect(answered.mock.calls).toEqual([["answer"]]);
    expect(ask).toHaveBeenCalledTimes(3);
  });

  it("is not asked for again, nor shown, once it is no longer wanted", async () => {
    let answer = (_: string) => {};
    const late = vi.fn(() => new Promise<string>((resolve) => (answer = resolve)));
    const failing = vi.fn().mockRejectedValue("no signal");
    const [answered, failed] = [vi.fn(), vi.fn()];
    const stops = [askUntilAnswered(late, answered, failed), askUntilAnswered(failing, answered, failed)];
    await vi.advanceTimersByTimeAsync(0);
    stops.forEach((stop) => stop());
    answer("too late");
    await vi.advanceTimersByTimeAsync(AGAIN_MS * 10);

    expect(answered).not.toHaveBeenCalled();
    expect(failing).toHaveBeenCalledTimes(1);
  });
});
