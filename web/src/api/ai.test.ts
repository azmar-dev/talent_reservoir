import { describe, expect, it } from "vitest";
import { budgetUsed, routesBody, testVariant } from "./ai";

describe("ai helpers", () => {
  it("leaves out purposes without a provider and a fallback equal to the provider", () => {
    expect(
      routesBody({
        extraction: { providerId: "a", fallbackProviderId: "b" },
        scoring: { providerId: "a", fallbackProviderId: "a" },
        attribution: { providerId: "", fallbackProviderId: "b" },
      }),
    ).toEqual([
      { purpose: "extraction", providerId: "a", fallbackProviderId: "b" },
      { purpose: "scoring", providerId: "a", fallbackProviderId: null },
    ]);
  });

  it("computes the share of the budget", () => {
    expect(budgetUsed(5, 20)).toBe(25);
    expect(budgetUsed("30", "20")).toBe(100);
    expect(budgetUsed(1, null)).toBeNull();
    expect(budgetUsed(0, 0)).toBe(100);
  });

  it("maps test states to badge variants", () => {
    expect(testVariant("Succeeded")).toBe("healthy");
    expect(testVariant("Requested")).toBe("degraded");
    expect(testVariant("Never")).toBe("neutral");
  });
});
