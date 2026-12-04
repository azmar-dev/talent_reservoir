import { useTranslation } from "react-i18next";
import type { TextSegment } from "@/api/search";
import { stageVariant, stars } from "@/api/candidates";
import { Badge } from "@/components/ui/badge";
import { cn } from "@/lib/utils";

/** Search highlights as text with <mark>: segments from the server, never HTML (doc 08, ADR 0013). */
export function Highlighted({ segments, fallback, className }: { segments?: readonly TextSegment[] | null; fallback?: string | null; className?: string }) {
  if (!segments?.length) return <span className={className}>{fallback ?? ""}</span>;
  return (
    <span className={className}>
      {segments.map((s, i) =>
        s.match ? (
          <mark key={i} className="rounded-sm bg-accent/30 px-0.5 text-foreground">
            {s.text}
          </mark>
        ) : (
          <span key={i}>{s.text}</span>
        ),
      )}
    </span>
  );
}

/** Advisory fit as 1–5 stars plus the score (rule 5: never an automatic decision). */
export function FitStars({ score, rating, className }: { score?: number | string | null; rating?: number | string | null; className?: string }) {
  const { t } = useTranslation();
  if (score === null || score === undefined) return <span className={cn("text-xs text-muted-foreground", className)}>{t("candidates.notScored")}</span>;
  const r = rating ?? Math.max(1, Math.ceil(Number(score) / 20));
  return (
    <span className={cn("inline-flex items-center gap-1 whitespace-nowrap text-sm", className)} title={t("candidates.fitTitle", { score })}>
      <span aria-hidden className="text-warning">
        {stars(r)}
      </span>
      <span className="tabular-nums text-muted-foreground">{String(score)}</span>
      <span className="sr-only">{t("candidates.fitTitle", { score })}</span>
    </span>
  );
}

export function StageBadge({ stage, className }: { stage: string; className?: string }) {
  const { t } = useTranslation();
  return (
    <Badge variant={stageVariant(stage)} className={className}>
      {t(`stage.${stage}`, { defaultValue: stage })}
    </Badge>
  );
}

export function StatusBadge({ status }: { status: string }) {
  const { t } = useTranslation();
  if (status === "Active") return null;
  return <Badge variant={status === "Hired" ? "healthy" : "unhealthy"}>{t(`candidates.status.${status}`, { defaultValue: status })}</Badge>;
}

/** A short date in the user's locale. */
export function ShortDate({ iso }: { iso?: string | null }) {
  if (!iso) return <span>—</span>;
  const d = new Date(iso);
  return (
    <time dateTime={iso} title={d.toLocaleString()}>
      {d.toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" })}
    </time>
  );
}
