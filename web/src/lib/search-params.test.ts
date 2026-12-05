import { describe, expect, it } from "vitest";
import { fromSearchRequest, hasFilters, parseSearchParams, toggleValue, toSearchRequest } from "./search-params";

describe("search params in the URL", () => {
  it("keeps valid values and drops malformed ones", () => {
    const p = parseSearchParams({
      q: "ifrs accountant",
      skills: ["IFRS", " IFRS ", "", 3],
      edu: "3",
      yMin: 2,
      yMax: "200",
      jobs: ["not-a-guid", "0196f3a2-0000-7000-8000-000000000001"],
      status: ["Active", "Bogus"],
      from: "2026-01-01",
      to: "01/02/2026",
      sort: "drop table",
      page: 1,
      deep: "1",
      extra: "ignored",
    });
    expect(p).toEqual({
      q: "ifrs accountant",
      skills: ["IFRS"],
      edu: 3,
      yMin: 2,
      jobs: ["0196f3a2-0000-7000-8000-000000000001"],
      status: ["Active"],
      from: "2026-01-01",
      deep: true,
    });
  });

  it("accepts a saved-search id from a digest link, and nothing else in its place", () => {
    const id = "0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";
    expect(parseSearchParams({ saved: id }).saved).toBe(id);
    expect(parseSearchParams({ saved: "../admin" }).saved).toBeUndefined();
    expect(parseSearchParams({ saved: 42 }).saved).toBeUndefined();
  });

  it("caps list lengths and text", () => {
    const p = parseSearchParams({ q: "x".repeat(500), tags: Array.from({ length: 40 }, (_, i) => `t${i}`) });
    expect(p.q).toHaveLength(200);
    expect(p.tags).toHaveLength(20);
  });

  it("builds the API request and round-trips a saved search", () => {
    const p = parseSearchParams({ q: "payroll", skills: ["Excel"], mode: "any", yMin: 3, cities: ["Riverton"], sort: "years_experience:desc", page: 3 });
    const req = toSearchRequest(p, ["skills"]);
    expect(req.filters?.skills).toEqual(["Excel"]);
    expect(req.filters?.skillsMode).toBe("any");
    expect(req.filters?.cities).toEqual(["Riverton"]);
    expect(req.page).toBe(3);
    expect(req.facets).toEqual(["skills"]);
    const { page: _page, ...withoutPage } = p;
    expect(fromSearchRequest(req)).toEqual(withoutPage);
  });

  it("toggles facet values and resets the page", () => {
    const p = toggleValue({ skills: ["SQL"], page: 4 }, "skills", "Python");
    expect(p).toEqual({ skills: ["SQL", "Python"] });
    expect(toggleValue(p, "skills", "SQL")).toEqual({ skills: ["Python"] });
    expect(toggleValue({ skills: ["SQL"] }, "skills", "SQL")).toEqual({});
  });

  it("knows when filters are set", () => {
    expect(hasFilters({ q: "x", sort: "last_seen_at:desc", page: 2 })).toBe(false);
    expect(hasFilters({ q: "x", langs: ["English"] })).toBe(true);
  });
});
