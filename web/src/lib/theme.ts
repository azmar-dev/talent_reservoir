/**
 * Organization theming (ADR 0007). Turns the admin's branding settings into CSS variables for light and
 * dark mode, keeping text readable whatever colours were picked (WCAG contrast checks with fallbacks).
 * No organization's colours live here: unset values give the product's neutral theme.
 */

export type Mode = "light" | "dark";
export type ModePreference = Mode | "system";

export interface ThemeInput {
  primaryColor?: string | null;
  accentColor?: string | null;
  darkSurfaceColor?: string | null;
  mutedColor?: string | null;
  headingFont?: string;
  bodyFont?: string;
  cornerStyle?: string;
}

type Rgb = [number, number, number];

const WHITE = "#ffffff";
const INK = "#171717"; // neutral text
const NEUTRAL_PRIMARY = "#262626";
const NEUTRAL_DARK_SURFACE = "#111113";
const HEX = /^#[0-9a-f]{6}$/i;

export const isHex = (v: string | null | undefined): v is string => !!v && HEX.test(v);

function rgb(hex: string): Rgb {
  const n = parseInt(hex.slice(1), 16);
  return [(n >> 16) & 255, (n >> 8) & 255, n & 255];
}

function hex([r, g, b]: Rgb): string {
  return "#" + [r, g, b].map((c) => Math.round(Math.min(255, Math.max(0, c))).toString(16).padStart(2, "0")).join("");
}

/** WCAG relative luminance. */
export function luminance(color: string): number {
  const [r, g, b] = rgb(color).map((c) => {
    const s = c / 255;
    return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  }) as Rgb;
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

/** WCAG contrast ratio (1–21). */
export function contrast(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x) as [number, number];
  return (hi + 0.05) / (lo + 0.05);
}

/** Mixes `color` into `base`; amount 0 = base, 1 = color. */
export function mix(color: string, base: string, amount: number): string {
  const c = rgb(color);
  const b = rgb(base);
  return hex([0, 1, 2].map((i) => b[i]! + (c[i]! - b[i]!) * amount) as Rgb);
}

/** White or ink text, whichever reads better on `background`. */
export function onColor(background: string): string {
  return contrast(background, WHITE) >= contrast(background, INK) ? WHITE : INK;
}

/**
 * Moves `color` towards `towards` until it reaches `ratio` against `against` (or gives up at the end colour).
 * With `asFill`, the result must also carry readable text itself (it is used as a button background).
 */
function ensureContrast(color: string, against: string, ratio: number, towards: string, asFill = false): string {
  for (let step = 0; step <= 20; step++) {
    const c = mix(towards, color, step / 20);
    if (contrast(c, against) >= ratio && (!asFill || contrast(onColor(c), c) >= 4.5)) return c;
  }
  return towards;
}

export const FONTS: Record<string, { label: string; family: string; load?: () => Promise<unknown> }> = {
  system: { label: "System default", family: 'system-ui, -apple-system, "Segoe UI", Roboto, "Noto Sans", "Noto Sans Arabic", sans-serif' },
  inter: { label: "Inter", family: '"Inter Variable", system-ui, sans-serif', load: () => import("@fontsource-variable/inter") },
  "noto-sans": { label: "Noto Sans", family: '"Noto Sans Variable", system-ui, sans-serif', load: () => import("@fontsource-variable/noto-sans") },
  vazirmatn: { label: "Vazirmatn (Latin, Arabic, Kurdish)", family: '"Vazirmatn Variable", system-ui, sans-serif', load: () => import("@fontsource-variable/vazirmatn") },
  "noto-kufi-arabic": {
    label: "Noto Kufi Arabic",
    family: '"Noto Kufi Arabic Variable", "Vazirmatn Variable", system-ui, sans-serif',
    load: () => import("@fontsource-variable/noto-kufi-arabic"),
  },
  "jetbrains-mono": { label: "JetBrains Mono", family: '"JetBrains Mono Variable", ui-monospace, monospace', load: () => import("@fontsource-variable/jetbrains-mono") },
};

const RADII: Record<string, [string, string, string]> = {
  square: ["0.125rem", "0.125rem", "0.25rem"],
  soft: ["0.25rem", "0.375rem", "0.625rem"],
  round: ["0.5rem", "0.75rem", "1rem"],
};

export function fontFamily(key: string | undefined): string {
  return (FONTS[key ?? "system"] ?? FONTS.system)!.family;
}

/** Loads the bundled font files a theme needs (only the ones in use are downloaded). */
export async function loadFonts(input: ThemeInput): Promise<void> {
  await Promise.all([input.headingFont, input.bodyFont].map((k) => FONTS[k ?? "system"]?.load?.()));
}

/** CSS custom properties for one mode. Every text/background pair meets WCAG AA (4.5:1) where text is involved. */
export function themeVariables(input: ThemeInput, mode: Mode): Record<string, string> {
  const brand = isHex(input.primaryColor) ? input.primaryColor : NEUTRAL_PRIMARY;
  const accentIn = isHex(input.accentColor) ? input.accentColor : null;
  const [rSm, rMd, rLg] = RADII[input.cornerStyle ?? "soft"] ?? RADII.soft!;

  let background: string, foreground: string, primary: string, muted: string, border: string, mutedForeground: string, surface: string;
  if (mode === "light") {
    background = WHITE;
    surface = WHITE;
    // A very dark brand colour makes good body text (e.g. a navy); otherwise neutral ink.
    foreground = contrast(brand, WHITE) >= 10 ? brand : INK;
    primary = ensureContrast(brand, WHITE, 4.5, "#000000", true);
    muted = mix(brand, WHITE, 0.05);
    border = mix(brand, WHITE, 0.16);
    const m = isHex(input.mutedColor) ? input.mutedColor : mix(foreground, WHITE, 0.62);
    mutedForeground = ensureContrast(m, muted, 4.5, foreground);
  } else {
    const dark = isHex(input.darkSurfaceColor) && luminance(input.darkSurfaceColor) < 0.08 ? input.darkSurfaceColor : NEUTRAL_DARK_SURFACE;
    background = dark;
    surface = mix(WHITE, dark, 0.04);
    foreground = "#f4f6f8";
    // In dark mode a dark brand colour disappears: use the accent if it stands out, else lighten the brand.
    primary = accentIn && contrast(accentIn, dark) >= 4.5 ? accentIn : ensureContrast(brand, dark, 4.5, WHITE, true);
    muted = mix(WHITE, dark, 0.07);
    border = mix(WHITE, dark, 0.16);
    const m = isHex(input.mutedColor) ? input.mutedColor : mix(WHITE, dark, 0.62);
    mutedForeground = ensureContrast(m, muted, 4.5, foreground);
  }
  const accent = accentIn && contrast(accentIn, background) >= 3 ? accentIn : primary;

  return {
    "--color-background": background,
    "--color-surface": surface,
    "--color-foreground": foreground,
    "--color-muted": muted,
    "--color-muted-foreground": mutedForeground,
    "--color-border": border,
    "--color-primary": primary,
    "--color-primary-foreground": onColor(primary),
    "--color-accent": accent,
    "--color-accent-foreground": onColor(accent),
    // Header in "brand" style: the brand colour itself in light mode, a raised surface in dark mode.
    "--color-brand": mode === "light" ? brand : surface,
    "--color-brand-foreground": onColor(mode === "light" ? brand : surface),
    "--font-heading": fontFamily(input.headingFont),
    "--font-body": fontFamily(input.bodyFont),
    "--radius-sm": rSm,
    "--radius-md": rMd,
    "--radius-lg": rLg,
  };
}

/** Whether the brand header is dark (picks the dark-background logo). */
export function brandHeaderIsDark(input: ThemeInput, mode: Mode): boolean {
  const v = themeVariables(input, mode);
  return v["--color-brand-foreground"] === WHITE;
}

const PREF_KEY = "talent-reservoir.appearance";

/** The user's own choice on this device; null = follow the organization's default. */
export function readModePreference(): ModePreference | null {
  try {
    const v = globalThis.localStorage?.getItem(PREF_KEY);
    return v === "light" || v === "dark" || v === "system" ? v : null;
  } catch {
    return null;
  }
}

export function writeModePreference(v: ModePreference | null) {
  try {
    if (v) globalThis.localStorage?.setItem(PREF_KEY, v);
    else globalThis.localStorage?.removeItem(PREF_KEY);
  } catch {
    /* storage disabled: the choice lasts for this page only */
  }
}

export function resolveMode(preference: ModePreference | null, orgDefault: string | undefined, systemPrefersDark: boolean): Mode {
  const p = preference ?? (orgDefault === "dark" || orgDefault === "system" ? orgDefault : "light");
  return p === "system" ? (systemPrefersDark ? "dark" : "light") : p;
}
