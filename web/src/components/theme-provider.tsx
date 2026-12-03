import { createContext, use, useEffect, useMemo, useState, useSyncExternalStore, type ReactNode } from "react";
import { useTranslation } from "react-i18next";
import { useBranding, type Branding } from "@/api/branding";
import { brandHeaderIsDark, loadFonts, readModePreference, resolveMode, themeVariables, writeModePreference, type Mode, type ModePreference } from "@/lib/theme";

interface ThemeState {
  branding: Branding | undefined;
  mode: Mode;
  /** This device's choice; null follows the organization's default. */
  preference: ModePreference | null;
  setPreference: (p: ModePreference | null) => void;
  /** The logo that reads on the current header, or null (show the name instead). */
  headerLogo: string | null;
  /** The logo for plain page backgrounds (sign-in page). */
  pageLogo: string | null;
}

const ThemeContext = createContext<ThemeState | null>(null);

export function useTheme(): ThemeState {
  const ctx = use(ThemeContext);
  if (!ctx) throw new Error("useTheme must be used inside <ThemeProvider>");
  return ctx;
}

const darkQuery = "(prefers-color-scheme: dark)";
const subscribeSystem = (cb: () => void) => {
  const mq = globalThis.matchMedia?.(darkQuery);
  mq?.addEventListener("change", cb);
  return () => mq?.removeEventListener("change", cb);
};
const systemPrefersDark = () => globalThis.matchMedia?.(darkQuery).matches ?? false;

/** Applies the organization's theme to the whole app, signed in or not (ADR 0007). */
export function ThemeProvider({ children }: { children: ReactNode }) {
  const { t } = useTranslation();
  const { data: branding } = useBranding();
  const [preference, setPref] = useState<ModePreference | null>(readModePreference);
  const systemDark = useSyncExternalStore(subscribeSystem, systemPrefersDark, () => false);
  const mode = resolveMode(preference, branding?.defaultMode, systemDark);
  const brandHeader = branding?.headerStyle === "brand";

  useEffect(() => {
    const root = document.documentElement;
    const vars = themeVariables(branding ?? {}, mode);
    for (const [k, v] of Object.entries(vars)) root.style.setProperty(k, v);
    root.dataset.theme = mode;
    root.style.colorScheme = mode;
    if (branding) void loadFonts(branding);
  }, [branding, mode]);

  useEffect(() => {
    const name = branding?.displayName;
    document.title = name ? `${name} · ${t("product.name")}` : t("product.name");
    setFavicon(branding?.iconUrl ?? null);
  }, [branding?.displayName, branding?.iconUrl, t]);

  const value = useMemo<ThemeState>(() => {
    const darkHeader = brandHeader ? brandHeaderIsDark(branding ?? {}, mode) : mode === "dark";
    const pick = (dark: boolean) => (dark ? (branding?.logoDarkUrl ?? null) : (branding?.logoLightUrl ?? null));
    return {
      branding,
      mode,
      preference,
      setPreference: (p) => {
        writeModePreference(p);
        setPref(p);
      },
      headerLogo: pick(darkHeader),
      pageLogo: pick(mode === "dark"),
    };
  }, [branding, mode, preference, brandHeader]);

  return <ThemeContext value={value}>{children}</ThemeContext>;
}

function setFavicon(href: string | null) {
  let link = document.querySelector<HTMLLinkElement>('link[rel="icon"]');
  if (!href) {
    link?.remove();
    return;
  }
  if (!link) {
    link = document.createElement("link");
    link.rel = "icon";
    document.head.append(link);
  }
  link.type = "image/png";
  link.href = href;
}
