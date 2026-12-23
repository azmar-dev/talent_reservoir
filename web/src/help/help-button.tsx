import { CircleHelp } from "lucide-react";
import { useTranslation } from "react-i18next";
import { cn } from "@/lib/utils";
import { useOptionalHelp } from "./help-context";

/**
 * The "?" beside a field or anything that may be unclear (Phase 9b). `topic` is "<page>.<section>", e.g.
 * "sources.address"; a test fails when a topic has no help entry. `label` names what it explains, for screen readers.
 * Out of the Tab order (tabIndex -1), so tabbing goes from field to field; it opens by click or tap. Keyboard users
 * reach the same help through the page's Help button in the header, which stays tabbable.
 */
export function HelpButton({ topic, label, className }: { topic: string; label: string; className?: string }) {
  const { t } = useTranslation();
  const help = useOptionalHelp();
  if (!help) return null;
  const [page = "", section] = topic.split(".", 2);
  return (
    <button
      type="button"
      data-help-topic={topic}
      data-help-trigger
      tabIndex={-1}
      title={t("help.about", { label })}
      onClick={(e) => {
        e.preventDefault(); // inside a <label>: do not toggle or focus the control
        e.stopPropagation();
        help.open({ kind: "page", id: page, section }, e.currentTarget);
      }}
      className={cn(
        "inline-flex size-5 shrink-0 items-center justify-center rounded-full text-muted-foreground align-middle hover:text-foreground focus-visible:outline-2 focus-visible:outline-offset-1 focus-visible:outline-ring",
        className,
      )}
    >
      <CircleHelp className="size-4" aria-hidden />
      {/* The name comes from text, not aria-label, so the button is never mistaken for the field's label. */}
      <span className="sr-only">{t("help.about", { label })}</span>
    </button>
  );
}
