import { useRouterState } from "@tanstack/react-router";
import { ArrowLeft, BookOpen, CircleHelp, X } from "lucide-react";
import { useEffect, useMemo, useRef } from "react";
import { useTranslation } from "react-i18next";
import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";
import { type HelpDoc, helpGuides, helpPages, withProduct } from "./content";
import { useHelp } from "./help-context";
import { Blocks, Inline, type LinkHandler, parseBlocks } from "./markdown";
import { helpPageFor } from "./pages";

/**
 * The help sidebar (Phase 9b): at most half the page wide, narrower on large screens. It is not a modal: nothing
 * dims the page. Esc or Close shuts it and focus goes back to the "?" that opened it; a click anywhere outside it,
 * or moving to another page, shuts it and leaves focus where the person is. Another "?" switches the topic instead.
 */
export function HelpSidebar() {
  const { t } = useTranslation();
  const { stack, push, back, close } = useHelp();
  const target = stack.at(-1);
  const doc: HelpDoc | undefined = target ? (target.kind === "page" ? helpPages[target.id] : helpGuides[target.id]) : undefined;
  const heading = useRef<HTMLHeadingElement>(null);
  const panel = useRef<HTMLElement>(null);
  const product = t("product.name");
  const pathname = useRouterState({ select: (s) => s.location.pathname });

  // Another page: its help is different, so the sidebar closes.
  const openedOn = useRef(pathname);
  useEffect(() => {
    if (pathname !== openedOn.current && target) close({ restoreFocus: false });
    openedOn.current = pathname;
  }, [pathname, target, close]);

  // A click (or touch) outside closes it; a "?" or the page's Help button opens its own topic instead.
  useEffect(() => {
    if (!target) return;
    const onDown = (e: PointerEvent) => {
      const el = e.target as Element | null;
      if (!el || panel.current?.contains(el) || el.closest?.("[data-help-trigger]")) return;
      close({ restoreFocus: false });
    };
    document.addEventListener("pointerdown", onDown);
    return () => document.removeEventListener("pointerdown", onDown);
  }, [target, close]);

  useEffect(() => {
    if (!target) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape" && !e.defaultPrevented) close(); // a dialog that handled Esc keeps the help open
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [target, close]);

  // Open at the section asked for (highlighted), or at the top.
  useEffect(() => {
    if (!target) return;
    const el = target.section ? document.getElementById(`help-sec-${target.section}`) : null;
    if (el) {
      el.scrollIntoView({ block: "start" });
      el.focus({ preventScroll: true });
    } else heading.current?.focus();
  }, [target]);

  const links: LinkHandler = useMemo(
    () => ({
      guide: (id) => push({ kind: "guide", id }),
      section: (id) => document.getElementById(`help-sec-${id}`)?.scrollIntoView({ block: "start", behavior: "smooth" }),
    }),
    [push],
  );

  if (!target) return null;
  return (
    <aside
      ref={panel}
      aria-labelledby="help-title"
      data-testid="help-sidebar"
      className="fixed inset-y-0 end-0 z-40 flex w-full flex-col border-s-2 border-primary/25 bg-muted shadow-2xl sm:w-[min(50vw,38rem)]"
    >
      <div className="flex items-center gap-2 border-b border-border bg-background px-4 py-3">
        {stack.length > 1 && (
          <Button variant="ghost" size="sm" onClick={back} aria-label={t("help.back")}>
            <ArrowLeft className="size-4 rtl:rotate-180" aria-hidden />
          </Button>
        )}
        {target.kind === "guide" ? <BookOpen className="size-4 text-primary" aria-hidden /> : <CircleHelp className="size-4 text-primary" aria-hidden />}
        <h2 id="help-title" ref={heading} tabIndex={-1} className="flex-1 font-semibold outline-none">
          {doc ? withProduct(doc.title, product) : t("help.missing")}
        </h2>
        <Button variant="ghost" size="sm" onClick={() => close()} aria-label={t("help.close")}>
          <X className="size-4" aria-hidden />
        </Button>
      </div>
      <div className="flex-1 overflow-y-auto px-5 pb-10 pt-2 text-sm leading-relaxed" data-testid="help-body">
        {target.kind === "guide" && <p className="mt-2 text-xs font-medium uppercase tracking-wide text-muted-foreground">{t("help.guide")}</p>}
        {doc && (
          <>
            <Blocks blocks={parseBlocks(withProduct(doc.intro, product))} links={links} />
            {doc.sections.map((s) => (
              <section
                key={s.id}
                id={`help-sec-${s.id}`}
                tabIndex={-1}
                data-help-section={s.id}
                className={cn(
                  "mt-5 scroll-mt-2 rounded-md outline-none",
                  target.section === s.id && "-mx-2 bg-accent/10 px-2 py-1 ring-2 ring-accent",
                )}
              >
                <h3 className="text-base font-semibold">
                  <Inline text={withProduct(s.title, product)} links={links} />
                </h3>
                <Blocks blocks={parseBlocks(withProduct(s.body, product))} links={links} />
              </section>
            ))}
          </>
        )}
      </div>
    </aside>
  );
}

/** The header's Help button: help for the page on screen. */
export function PageHelpButton({ className }: { className?: string }) {
  const { t } = useTranslation();
  const { open } = useHelp();
  const pathname = useRouterState({ select: (s) => s.location.pathname });
  const page = helpPageFor(pathname);
  if (!page || !helpPages[page]) return null;
  return (
    <Button variant="ghost" size="sm" className={className} data-testid="page-help" data-help-trigger onClick={(e) => open({ kind: "page", id: page }, e.currentTarget)}>
      <CircleHelp className="size-4" aria-hidden /> {t("help.button")}
    </Button>
  );
}
