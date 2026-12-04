import { describe, expect, it } from "vitest";
import { dictionaries } from ".";
import * as camera from "./camera";
import * as cycle from "./cycle";
import * as dose from "./dose";
import * as errors from "./errors";
import * as foods from "./foods";
import * as glucose from "./glucose";
import * as log from "./log";
import * as meal from "./meal";
import * as record from "./record";
import * as settings from "./settings";
import * as widget from "./widget";

const parts = { camera, cycle, dose, errors, foods, glucose, log, meal, record, settings, widget };

// The modules are spread into one dictionary, where a key two of them define would silently keep the later one.
describe("the i18n modules", () => {
  it("never define the same key twice", () => {
    const owners = new Map<string, string[]>();
    for (const [name, part] of Object.entries(parts)) {
      for (const key of Object.keys(part.en)) owners.set(key, [...(owners.get(key) ?? []), name]);
    }

    expect([...owners].filter(([, names]) => names.length > 1)).toEqual([]);
    expect(Object.keys(dictionaries.en)).toHaveLength(owners.size);
  });
});
