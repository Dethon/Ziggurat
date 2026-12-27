import { describe, expect, it } from "vitest";
import { openTries } from "./tries";

// An answer that comes when the test says so.
function slow() {
  const { promise, resolve } = Promise.withResolvers<string | null>();
  let asked = 0;
  return { work: () => (asked++, promise), answer: resolve, asked: () => asked };
}

describe("what a card asks with one tap", () => {
  // Two taps on Walk made two sessions, or one and a refusal of it.
  it("takes no second tap while the first is on its way", async () => {
    const tries = openTries();
    const [walk, gym] = [slow(), slow()];
    const first = tries.tap(walk.work);
    expect(tries.state().busy).toBe(true);
    await tries.tap(gym.work);
    expect(gym.asked()).toBe(0);

    walk.answer(null);
    await first;
    expect(tries.state()).toEqual({ busy: false, error: null });
    gym.answer(null);
    await tries.tap(gym.work);
    expect(gym.asked()).toBe(1);
  });

  // Her account's card went on saying it could not be unlinked over the one that had been.
  it("says why it failed until the next try, whatever that one is", async () => {
    const tries = openTries();
    await tries.tap(async () => "No connection.");
    expect(tries.state()).toEqual({ busy: false, error: "No connection." });

    const next = slow();
    const trying = tries.tap(next.work);
    expect(tries.state().error).toBeNull();
    next.answer(null);
    await trying;
    expect(tries.state().error).toBeNull();
  });

  // The second of two measurements she had confirmed was to go stayed, with nothing said.
  it("sends what she confirmed though another is on its way, and says whichever fails", async () => {
    const tries = openTries();
    const [weight, height] = [slow(), slow()];
    const all = [tries.ask(weight.work), tries.ask(height.work)];
    expect([weight.asked(), height.asked()]).toEqual([1, 1]);

    weight.answer("No connection.");
    await all[0];
    expect(tries.state()).toEqual({ busy: true, error: "No connection." });
    height.answer(null);
    await all[1];
    expect(tries.state()).toEqual({ busy: false, error: "No connection." });
  });

  it("takes the next tap after one that broke", async () => {
    const tries = openTries();
    await expect(tries.tap(() => Promise.reject(new Error("a bug")))).rejects.toThrow("a bug");
    expect(tries.state().busy).toBe(false);
  });

  it("says that the list could not be read, until it was", () => {
    const tries = openTries();
    const heard: (string | null)[] = [];
    const stop = tries.subscribe(() => heard.push(tries.state().error));
    tries.unread("It could not be read.");
    tries.unread(null);
    stop();
    tries.unread("Unheard.");
    expect(heard).toEqual(["It could not be read.", null]);
  });

  // A walk refused over one already going has the list read again, and whatever comes of that reading is no
  // answer to the walk.
  it("keeps why a try was refused, whether the list is then read or not", async () => {
    const tries = openTries();
    await tries.tap(async () => "There's already a session going.");
    tries.unread("No connection.");
    expect(tries.state().error).toBe("There's already a session going.");
    tries.unread(null);
    expect(tries.state().error).toBe("There's already a session going.");

    tries.unread("No connection.");
    tries.say(null);
    expect(tries.state().error).toBe("No connection.");
  });
});
