import { describe, expect, it } from "vitest";
import { safeRedirect } from "./redirect";

describe("safeRedirect", () => {
  it("keeps same-app paths", () => {
    expect(safeRedirect("/admin/users?x=1")).toBe("/admin/users?x=1");
  });
  it.each([undefined, "", "https://evil.example", "//evil.example", "/\\evil.example", "javascript:alert(1)", "/\t/evil.example", "/%2F/evil.example", "/%5Cevil.example"])("refuses %s", (t) => {
    expect(safeRedirect(t)).toBe("/");
  });
});
