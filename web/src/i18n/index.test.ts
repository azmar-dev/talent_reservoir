import { describe, expect, it } from "vitest";
import en from "./locales/en.json";
import i18n from "./index";

describe("i18n", () => {
  it("translates keys that contain a colon (search sort values)", () => {
    expect(i18n.t("search.sorts.last_seen_at:desc")).toBe("Last seen");
    for (const [key, label] of Object.entries(en.search.sorts)) expect(i18n.t(`search.sorts.${key}`)).toBe(label);
  });
});
