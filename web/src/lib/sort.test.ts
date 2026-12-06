import { describe, expect, it } from "vitest";
import { nextSort, sortRows } from "./sort";

describe("sorting", () => {
  it("sorts text case-insensitively with numbers by value, either way, empty values last", () => {
    const rows = ["beta", null, "Alpha", "job 10", "", "job 9"];
    expect(sortRows(rows, (r) => r, "asc")).toEqual(["Alpha", "beta", "job 9", "job 10", null, ""]);
    expect(sortRows(rows, (r) => r, "desc")).toEqual(["job 10", "job 9", "beta", "Alpha", null, ""]);
  });

  it("sorts dates given as ISO text and booleans", () => {
    expect(sortRows(["2026-02-01T00:00:00Z", "2025-12-31T00:00:00Z"], (r) => r, "asc")).toEqual(["2025-12-31T00:00:00Z", "2026-02-01T00:00:00Z"]);
    expect(sortRows([true, false, true], (r) => r, "asc")).toEqual([false, true, true]);
  });

  it("flips the same column and starts a new one in its natural direction", () => {
    const first = (c: "name" | "date") => (c === "date" ? "desc" : "asc");
    expect(nextSort({ by: "name", dir: "asc" }, "name", first)).toEqual({ by: "name", dir: "desc" });
    expect(nextSort({ by: "name", dir: "desc" }, "date", first)).toEqual({ by: "date", dir: "desc" });
  });
});
