import { describe, expect, it } from "vitest";
import { openReads } from "./reads";

// Each time the list is asked for, its answer waits for the test.
function server() {
  const asked: { answer: (list: string[]) => void; fail: (why: unknown) => void }[] = [];
  const ask = () => new Promise<string[]>((answer, fail) => asked.push({ answer, fail }));
  return { asked, ask };
}

function screen() {
  const shown: string[][] = [];
  const failed: unknown[] = [];
  return { shown, failed, show: (list: string[]) => void shown.push(list), fail: (why: unknown) => void failed.push(why) };
}

describe("a list a screen reads again", () => {
  // A dose saved while the list read for a refusal was still on its way was taken off the log by it.
  it("is asked for once more when something on it was saved while it was on its way", async () => {
    const [{ asked, ask }, { shown, show, fail }] = [server(), screen()];
    const reads = openReads();
    const reading = reads.read(ask, show, fail);
    reads.changed();
    asked[0].answer(["without the dose"]);
    await Promise.resolve();
    expect(shown).toEqual([]);
    await expect.poll(() => asked.length).toBe(2);

    asked[1].answer(["with the dose"]);
    await reading;
    expect(shown).toEqual([["with the dose"]]);
  });

  it("is shown as it was last asked for, whichever answer comes first", async () => {
    const [{ asked, ask }, { shown, failed, show, fail }] = [server(), screen()];
    const reads = openReads();
    const all = [reads.read(ask, show, fail), reads.read(ask, show, fail), reads.read(ask, show, fail)];
    asked[2].answer(["last"]);
    asked[0].answer(["first"]);
    asked[1].fail(new Error("lost"));
    await Promise.all(all);
    expect(shown).toEqual([["last"]]);
    expect(failed).toEqual([]);
  });

  it("says that it could not be read", async () => {
    const [{ asked, ask }, { shown, failed, show, fail }] = [server(), screen()];
    const reading = openReads().read(ask, show, fail);
    asked[0].fail("no signal");
    await reading;
    expect([shown, failed]).toEqual([[], ["no signal"]]);
  });
});
