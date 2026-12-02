import { describe, expect, it } from "vitest";
import { bloodBounds, inFuture, readBlood, restoredReading, typedBlood } from "./blood";
import type { BloodReading } from "./types";

describe("readBlood", () => {
  it("reads mg/dL as she typed it", () => {
    expect(readBlood("52", "mgdl")).toBe(52);
    expect(readBlood(" 600 ", "mgdl")).toBe(600);
  });

  it("keeps mmol/L as mg/dL to a tenth, so it reads back as she typed it", () => {
    expect(readBlood("2,8", "mmol")).toBe(50.4);
    expect(readBlood("2.8", "mmol")).toBe(50.4);
    expect(typedBlood(readBlood("2.8", "mmol") as number, "mmol")).toBe("2.8");
  });

  it("asks for a number when there is none", () => {
    expect(readBlood("", "mgdl")).toBe("bloodMissing");
    expect(readBlood("lo", "mgdl")).toBe("bloodNotANumber");
    expect(readBlood("5,2,1", "mmol")).toBe("bloodNotANumber");
  });

  it("refuses what a meter cannot read, in either unit", () => {
    expect(readBlood("19", "mgdl")).toBe("bloodOutOfRange");
    expect(readBlood("601", "mgdl")).toBe("bloodOutOfRange");
    expect(readBlood("1.1", "mmol")).toBe("bloodOutOfRange");
    expect(readBlood("33.4", "mmol")).toBe("bloodOutOfRange");
    expect(readBlood("1.2", "mmol")).toBe(21.6);
    expect(readBlood("33.3", "mmol")).toBe(599.9);
  });
});

describe("bloodBounds", () => {
  it("says the meter's range as she types it: only what readBlood keeps", () => {
    expect(bloodBounds("mgdl")).toEqual({ low: "20", high: "600" });
    expect(bloodBounds("mmol")).toEqual({ low: "1.2", high: "33.3" });
  });
});

describe("inFuture", () => {
  const now = new Date("2026-12-02T10:00:00Z");

  it("is a time past the few minutes a phone's clock may run ahead, as the server refuses it", () => {
    expect(inFuture(new Date("2026-12-02T10:05:00Z").toISOString(), now)).toBe(false);
    expect(inFuture(new Date("2026-12-02T10:06:00Z").toISOString(), now)).toBe(true);
  });
});

describe("typedBlood", () => {
  it("shows mg/dL whole and mmol/L to one decimal", () => {
    expect(typedBlood(50.4, "mgdl")).toBe("50");
    expect(typedBlood(52, "mmol")).toBe("2.9");
  });
});

describe("restoredReading", () => {
  it("saves a deleted reading again with every value she recorded", () => {
    const reading: BloodReading = { id: "r1", mgPerDl: 52, measuredAt: "2026-12-02T10:00:00Z", note: "shaky" };
    expect(restoredReading(reading)).toEqual({ mgPerDl: 52, measuredAt: "2026-12-02T10:00:00Z", note: "shaky" });
  });
});
