import { describe, expect, it } from "vitest";
import { safeRedirect } from "./redirect";

describe("safeRedirect", () => {
  it("keeps same-app paths", () => {
    expect(safeRedirect("/admin/users?x=1")).toBe("/admin/users?x=1");
  });
  it.each([undefined, "", "https://evil.example", "//evil.example", "/\\evil.example", "javascript:alert(1)"])("refuses %s", (t) => {
    expect(safeRedirect(t)).toBe("/");
  });
});
