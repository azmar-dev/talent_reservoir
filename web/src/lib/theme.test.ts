import { describe, expect, it } from "vitest";
import { contrast, mix, onColor, resolveMode, themeVariables } from "./theme";

const pairs = (v: Record<string, string>): [string, string][] => [
  [v["--color-foreground"]!, v["--color-background"]!],
  [v["--color-muted-foreground"]!, v["--color-muted"]!],
  [v["--color-primary-foreground"]!, v["--color-primary"]!],
  [v["--color-primary"]!, v["--color-background"]!],
  [v["--color-brand-foreground"]!, v["--color-brand"]!],
];

describe("contrast maths", () => {
  it("matches WCAG reference values", () => {
    expect(contrast("#000000", "#ffffff")).toBeCloseTo(21, 0);
    expect(contrast("#777777", "#ffffff")).toBeCloseTo(4.48, 1);
  });
  it("mixes linearly in sRGB", () => {
    expect(mix("#ffffff", "#000000", 0.5)).toBe("#808080");
  });
  it("picks readable text", () => {
    expect(onColor("#ffb000")).toBe("#171717");
    expect(onColor("#14213d")).toBe("#ffffff");
  });
});

describe("themeVariables", () => {
  const samples = [
    {},
    { primaryColor: "#14213d", accentColor: "#ffb000", darkSurfaceColor: "#14213d", mutedColor: "#6b7889" },
    { primaryColor: "#ffee00", accentColor: "#00ff00" }, // very light brand colours
    { primaryColor: "#1f6feb", mutedColor: "#eeeeee" }, // unreadable muted colour
    { primaryColor: "#000000", darkSurfaceColor: "#ffffff" }, // a "dark surface" that is not dark
  ];

  it.each(samples)("keeps text readable in both modes for %o", (input) => {
    for (const mode of ["light", "dark"] as const) {
      for (const [fg, bg] of pairs(themeVariables(input, mode))) expect(contrast(fg, bg), `${mode} ${fg} on ${bg}`).toBeGreaterThanOrEqual(4.5);
    }
  });

  it("uses a dark brand colour for text and the accent as primary in dark mode", () => {
    const input = { primaryColor: "#14213d", accentColor: "#ffb000", darkSurfaceColor: "#14213d" };
    expect(themeVariables(input, "light")["--color-foreground"]).toBe("#14213d");
    expect(themeVariables(input, "dark")["--color-background"]).toBe("#14213d");
    expect(themeVariables(input, "dark")["--color-primary"]).toBe("#ffb000");
  });

  it("maps fonts and corners from closed lists, falling back to defaults", () => {
    const v = themeVariables({ headingFont: "jetbrains-mono", bodyFont: "not-a-font", cornerStyle: "square" }, "light");
    expect(v["--font-heading"]).toContain("JetBrains Mono");
    expect(v["--font-body"]).toContain("system-ui");
    expect(v["--radius-md"]).toBe("0.125rem");
  });
});

describe("resolveMode", () => {
  it("prefers the user's choice, then the organization's default", () => {
    expect(resolveMode("dark", "light", false)).toBe("dark");
    expect(resolveMode(null, "dark", false)).toBe("dark");
    expect(resolveMode(null, "system", true)).toBe("dark");
    expect(resolveMode("system", "dark", false)).toBe("light");
    expect(resolveMode(null, undefined, true)).toBe("light");
  });
});
