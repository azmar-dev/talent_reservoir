import { createContext, type ReactNode, useCallback, useContext, useMemo, useRef, useState } from "react";

export type HelpTarget = { kind: "page"; id: string; section?: string } | { kind: "guide"; id: string; section?: string };

type HelpState = {
  /** The open document, and the trail of documents opened from it (Back returns along it). */
  stack: HelpTarget[];
  open: (target: HelpTarget, opener?: HTMLElement | null) => void;
  push: (target: HelpTarget) => void;
  back: () => void;
  /** Closes the help. Focus returns to the "?" that opened it, unless the person clicked elsewhere or left the page. */
  close: (options?: { restoreFocus?: boolean }) => void;
};

const HelpContext = createContext<HelpState | null>(null);

/** Help sidebar state for the whole app (Phase 9b). Closing returns focus to the "?" that opened it. */
export function HelpProvider({ children }: { children: ReactNode }) {
  const [stack, setStack] = useState<HelpTarget[]>([]);
  const opener = useRef<HTMLElement | null>(null);
  const open = useCallback((target: HelpTarget, from?: HTMLElement | null) => {
    opener.current = from ?? (document.activeElement as HTMLElement | null);
    setStack([target]);
  }, []);
  const push = useCallback((target: HelpTarget) => setStack((s) => [...s, target]), []);
  const back = useCallback(() => setStack((s) => (s.length > 1 ? s.slice(0, -1) : s)), []);
  const close = useCallback((options?: { restoreFocus?: boolean }) => {
    setStack([]);
    const el = opener.current;
    opener.current = null;
    if (options?.restoreFocus !== false && el?.isConnected) requestAnimationFrame(() => el.focus());
  }, []);
  const value = useMemo(() => ({ stack, open, push, back, close }), [stack, open, push, back, close]);
  return <HelpContext.Provider value={value}>{children}</HelpContext.Provider>;
}

export function useHelp(): HelpState {
  const ctx = useContext(HelpContext);
  if (!ctx) throw new Error("useHelp outside HelpProvider");
  return ctx;
}

/** For components that may render outside the provider (tests): no provider, no help button. */
export const useOptionalHelp = () => useContext(HelpContext);
