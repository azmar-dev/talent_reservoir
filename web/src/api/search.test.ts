import { describe, expect, it } from "vitest";
import { searchState, segmentText } from "./search";

describe("searchState", () => {
  it("reports each state", () => {
    expect(searchState(undefined)).toBe("unknown");
    expect(searchState({ available: false, pendingChanges: 0, indexedCandidates: null, rebuildQueued: false })).toBe("unavailable");
    expect(searchState({ available: true, pendingChanges: 3, indexedCandidates: 10, rebuildQueued: true })).toBe("rebuilding");
    expect(searchState({ available: true, pendingChanges: 3, indexedCandidates: 10, rebuildQueued: false })).toBe("catching-up");
    expect(searchState({ available: true, pendingChanges: 0, indexedCandidates: 10, rebuildQueued: false })).toBe("ready");
  });
});

describe("segmentText", () => {
  it("joins segments as plain text", () => {
    expect(segmentText([{ text: "Senior ", match: false }, { text: "<b>", match: true }])).toBe("Senior <b>");
    expect(segmentText(undefined)).toBe("");
  });
});
