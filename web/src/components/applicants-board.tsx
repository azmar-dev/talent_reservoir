import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { HelpButton } from "@/help/help-button";
import { Link } from "@tanstack/react-router";
import { ChevronLeft, ChevronRight } from "lucide-react";
import { useTranslation } from "react-i18next";
import { applicantsQuery, setStage, STAGES, suggestStage, type ApplicantRow, type Stage } from "@/api/candidates";
import { FitStars, ShortDate } from "@/components/candidate-bits";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/input";

/** The board's columns, in pipeline order; Rejected and Withdrawn are the last two. */
export function groupByStage(rows: readonly ApplicantRow[]): Record<Stage, ApplicantRow[]> {
  const groups = Object.fromEntries(STAGES.map((s) => [s, [] as ApplicantRow[]])) as Record<Stage, ApplicantRow[]>;
  for (const r of rows) (groups[r.stage as Stage] ?? groups.New).push(r);
  return groups;
}

/**
 * A job's applicants as a kanban by stage (doc 08). Cards move with buttons or a menu, so it works from the keyboard;
 * a HiringManager's move is a suggestion a Recruiter accepts (doc 06 §6). Ordered by advisory fit (rule 5).
 */
export function ApplicantsBoard({ jobId, staff }: { jobId: string; staff: boolean }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const applicants = useQuery(applicantsQuery(jobId));
  const move = useMutation({
    mutationFn: ({ id, stage }: { id: string; stage: Stage }) => (staff ? setStage(id, stage) : suggestStage(id, stage)),
    onSettled: async () => {
      await queryClient.invalidateQueries({ queryKey: ["jobs", "applicants", jobId] });
      await queryClient.invalidateQueries({ queryKey: ["dashboard"] });
      await queryClient.invalidateQueries({ queryKey: ["candidates"] });
    },
  });

  if (applicants.isPending) return <p className="text-sm text-muted-foreground">{t("common.loading")}</p>;
  if (applicants.isError) return <Alert>{t("common.error")}</Alert>;
  if (applicants.data.length === 0) return <p className="rounded-md border border-dashed border-border p-6 text-center text-sm text-muted-foreground">{t("board.empty")}</p>;
  const groups = groupByStage(applicants.data);

  return (
    <div className="flex flex-col gap-2">
      <p className="flex items-center gap-1 text-sm text-muted-foreground">
        {!staff && t("board.suggestHint")}
        <HelpButton topic="job.applicants" label={t("jobs.tabs.applicants")} />
      </p>
      {move.isError && <Alert>{move.error.message}</Alert>}
      <div className="flex gap-3 overflow-x-auto pb-2" data-testid="applicants-board" data-help-scope>
        {STAGES.map((stage, i) => (
          <section key={stage} aria-label={t(`stage.${stage}`)} className="flex w-64 shrink-0 flex-col gap-2 rounded-lg bg-muted p-2" data-testid={`column-${stage}`}>
            <h3 className="flex items-center justify-between px-1 text-sm font-medium">
              {t(`stage.${stage}`)} <span className="tabular-nums text-muted-foreground">{groups[stage].length}</span>
            </h3>
            {groups[stage].map((a) => (
              <article key={a.applicationId} className="flex flex-col gap-1.5 rounded-md border border-border bg-background p-2 text-sm" data-testid="applicant-card">
                <Link to="/candidates/$candidateId" params={{ candidateId: a.candidateId }} search={{ tab: "applications" }} className="font-medium hover:underline">
                  {a.candidateName ?? t("candidates.unnamed")}
                </Link>
                {a.headline && <p className="line-clamp-2 text-xs text-muted-foreground">{a.headline}</p>}
                <div className="flex flex-wrap items-center gap-2 text-xs">
                  <FitStars score={a.fitScore} rating={a.fitRating} />
                  {a.knockoutFailed && <Badge variant="unhealthy">{t("fit.knockout")}</Badge>}
                  {a.suggestedStage && <Badge variant="degraded">{t("board.suggested", { stage: t(`stage.${a.suggestedStage}`) })}</Badge>}
                </div>
                <div className="flex items-center gap-1 text-xs text-muted-foreground">
                  <ShortDate iso={a.receivedAt} />
                  <span className="ms-auto flex items-center gap-0.5">
                    <Button size="sm" variant="ghost" className="h-6 px-1" disabled={i === 0 || move.isPending}
                      onClick={() => move.mutate({ id: a.applicationId, stage: STAGES[i - 1]! })} aria-label={t("board.moveTo", { stage: t(`stage.${STAGES[i - 1] ?? stage}`), name: a.candidateName ?? a.candidateCode })}>
                      <ChevronLeft className="size-3.5" aria-hidden />
                    </Button>
                    <Select className="h-6 w-auto px-1 text-xs" value={stage} disabled={move.isPending} aria-label={t("board.stageOf", { name: a.candidateName ?? a.candidateCode })}
                      onChange={(e) => move.mutate({ id: a.applicationId, stage: e.target.value as Stage })}>
                      {STAGES.map((s) => (
                        <option key={s} value={s}>
                          {t(`stage.${s}`)}
                        </option>
                      ))}
                    </Select>
                    <Button size="sm" variant="ghost" className="h-6 px-1" disabled={i === STAGES.length - 1 || move.isPending}
                      onClick={() => move.mutate({ id: a.applicationId, stage: STAGES[i + 1]! })} aria-label={t("board.moveTo", { stage: t(`stage.${STAGES[i + 1] ?? stage}`), name: a.candidateName ?? a.candidateCode })}>
                      <ChevronRight className="size-3.5" aria-hidden />
                    </Button>
                  </span>
                </div>
              </article>
            ))}
          </section>
        ))}
      </div>
    </div>
  );
}
