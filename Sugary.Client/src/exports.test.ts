import { describe, expect, it } from "vitest";
import endpoints from "../../McpServerSugary/App/ExportEndpoints.cs?raw";
import { EXPORTS } from "./exports";

describe("the downloads in Settings", () => {
  it("are every table the server exports", () => {
    const served = [...endpoints.matchAll(/MapGet\("\/([a-z-]+)\.csv"/g)].map(([, table]) => table);
    expect(served.length).toBeGreaterThan(0);
    expect(EXPORTS.map(({ table }) => table).toSorted()).toEqual(served.toSorted());
  });
});
