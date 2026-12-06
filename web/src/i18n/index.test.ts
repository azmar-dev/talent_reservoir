import { describe, expect, it } from "vitest";
import en from "./locales/en.json";
import i18n from "./index";

describe("i18n", () => {
  it("translates every sort label", () => {
    for (const [key, label] of Object.entries(en.search.sorts)) expect(i18n.t(`search.sorts.${key}`)).toBe(label);
  });

  it("keeps a colon inside a key (no namespaces): it once turned sort labels into \"desc\"", () => {
    i18n.addResource("en", "translation", "test.last_seen_at:desc", "Last seen");
    expect(i18n.t("test.last_seen_at:desc")).toBe("Last seen");
  });
});
