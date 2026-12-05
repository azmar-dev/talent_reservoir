import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import type { TFunction } from "i18next";
import { useTranslation } from "react-i18next";
import { api, call, type Schemas } from "@/api/client";
import { CRITERION_STATUSES, fitQuery, type CriterionResult } from "@/api/candidates";
import { jobQuery } from "@/api/jobs";
import { FitStars } from "@/components/candidate-bits";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input, Select } from "@/components/ui/input";
import { HelpButton } from "@/help/help-button";

type Criterion = Schemas["RubricCriterion"];

/** What a rubric criterion asks for, in words. */
export function describeCriterion(c: Criterion | undefined, t: TFunction): string {
  if (!c) return t("fit.removedCriterion");
  switch (c.kind) {
    case "skill":
      return t("fit.kinds.skill", { value: c.value ?? "", min: c.min ?? "" }) + (c.min ? ` (${t("fit.minYears", { count: Number(c.min) })})` : "");
    case "years_experience":
      return t("fit.kinds.years", { count: Number(c.min ?? 0) });
    case "education":
      return t("fit.kinds.education", { level: t(`education.${c.minLevel}`, { defaultValue: c.minLevel ?? "" }) }) + (c.fields?.length ? ` · ${c.fields.join(", ")}` : "");
    case "language":
      return t("fit.kinds.language", { value: c.value ?? "", level: c.minLevel ?? "" });
    case "certification":
      return t("fit.kinds.certification", { value: c.value ?? "" });
    default:
      return c.text ?? t("fit.kinds.custom");
  }
}

const statusVariant = (s: string) => (s === "met" ? "healthy" : s === "partial" ? "degraded" : s === "unmet" ? "unhealthy" : "neutral");

/**
 * The job-fit breakdown (doc 04 §6, doc 08 Applications tab): per-criterion status, evidence and source, with
 * recruiter overrides. Advisory only (rule 5); the model and prompt version are shown with it.
 */
export function FitBreakdown({ jobId, applicationId, canOverride }: { jobId: string; applicationId: string; canOverride: boolean }) {
  const { t } = useTranslation();
  const fit = useQuery(fitQuery(jobId, applicationId));
  const job = useQuery(jobQuery(jobId));
  if (fit.isPending) return <p className="text-sm text-muted-foreground">{t("common.loading")}</p>;
  if (fit.isError || !fit.data) return <Alert>{t("common.error")}</Alert>;
  const f = fit.data;
  const b = f.breakdown as Schemas["FitBreakdown"] | null | undefined;
  if (!b) return <p className="text-sm text-muted-foreground">{t("fit.pending")}</p>;
  const criteria = new Map((job.data?.rubric?.criteria ?? []).map((c) => [c.id, c]));
  const [results, knockout, strengths, gaps, questions] = [b.criteria ?? [], b.knockout ?? [], b.strengths ?? [], b.gaps ?? [], b.interviewQuestions ?? []];

  return (
    <div className="flex flex-col gap-3" data-testid="fit-breakdown">
      <div className="flex flex-wrap items-center gap-3 text-sm">
        <FitStars score={f.score} rating={f.rating} />
        {f.knockoutFailed && <Badge variant="unhealthy">{t("fit.knockout")}</Badge>}
        {b.llmStatus === "NoProvider" && <Badge>{t("fit.noProvider")}</Badge>}
        {f.rubricVersion !== null && Number(f.rubricVersion) !== Number(f.currentRubricVersion) && <Badge variant="degraded">{t("fit.outdated")}</Badge>}
        <span className="ms-auto flex items-center gap-1 text-xs text-muted-foreground">
          {t("fit.advisory")} <HelpButton topic="candidate.fit" label={t("fit.show")} />
        </span>
      </div>
      {b.summary && <p className="text-sm">{b.summary}</p>}
      <ul className="flex flex-col divide-y divide-border rounded-md border border-border">
        {results.map((c) => (
          <CriterionRow key={c.id} result={c} criterion={criteria.get(c.id)} knockout={knockout.includes(c.id)} jobId={jobId} applicationId={applicationId} canOverride={canOverride} />
        ))}
      </ul>
      {(strengths.length > 0 || gaps.length > 0) && (
        <div className="grid gap-3 text-sm sm:grid-cols-2">
          {strengths.length > 0 && <List title={t("fit.strengths")} items={strengths} />}
          {gaps.length > 0 && <List title={t("fit.gaps")} items={gaps} />}
        </div>
      )}
      {questions.length > 0 && <List title={t("fit.questions")} items={questions} />}
      <p className="text-xs text-muted-foreground">
        {t("fit.provenance", { model: f.model ?? t("fit.rulesOnly"), prompt: f.promptVersion ?? "—", version: f.rubricVersion ?? "—" })}
      </p>
    </div>
  );
}

function List({ title, items }: { title: string; items: string[] }) {
  return (
    <div>
      <h4 className="mb-1 font-medium">{title}</h4>
      <ul className="list-disc ps-5 text-muted-foreground">
        {items.map((s, i) => (
          <li key={i}>{s}</li>
        ))}
      </ul>
    </div>
  );
}

function CriterionRow({
  result, criterion, knockout, jobId, applicationId, canOverride,
}: { result: CriterionResult; criterion?: Criterion; knockout: boolean; jobId: string; applicationId: string; canOverride: boolean }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [editing, setEditing] = useState(false);
  const [status, setStatus] = useState(result.status);
  const [note, setNote] = useState(result.note ?? "");
  const save = useMutation({
    mutationFn: () =>
      call(() =>
        api.PUT("/api/jobs/{jobId}/applications/{applicationId}/fit/criteria/{criterionId}", {
          params: { path: { jobId, applicationId, criterionId: result.id } },
          body: { status, note: note.trim() || null },
        }),
      ),
    onSuccess: async (view) => {
      queryClient.setQueryData(["fit", applicationId], view);
      setEditing(false);
      await queryClient.invalidateQueries({ queryKey: ["candidates"] });
      await queryClient.invalidateQueries({ queryKey: ["jobs", "applicants", jobId] });
    },
  });

  return (
    <li className="flex flex-col gap-1 p-3 text-sm" data-testid={`criterion-${result.id}`}>
      <div className="flex flex-wrap items-center gap-2">
        <Badge variant={statusVariant(result.status)}>{t(`fit.status.${result.status}`, { defaultValue: result.status })}</Badge>
        <span className="font-medium">{describeCriterion(criterion, t)}</span>
        <span className="text-xs text-muted-foreground">
          {t(`fit.importance.${result.importance}`, { defaultValue: result.importance })} · ×{String(result.weight)}
          {knockout && ` · ${t("fit.knockoutRule")}`}
        </span>
        <span className="ms-auto text-xs text-muted-foreground">{t(`fit.source.${result.source}`, { defaultValue: result.source })}</span>
        {canOverride && !editing && (
          <Button size="sm" variant="ghost" className="h-7" onClick={() => setEditing(true)}>
            {t("fit.override")}
          </Button>
        )}
      </div>
      {result.evidence && <p className="text-muted-foreground">“{result.evidence}”</p>}
      {editing && (
        <form
          data-help-scope
          className="mt-1 flex flex-wrap items-center gap-2"
          onSubmit={(e) => {
            e.preventDefault();
            save.mutate();
          }}
        >
          <Select className="h-8 w-auto" value={status} onChange={(e) => setStatus(e.target.value)} aria-label={t("fit.newStatus")}>
            {CRITERION_STATUSES.map((s) => (
              <option key={s} value={s}>
                {t(`fit.status.${s}`)}
              </option>
            ))}
          </Select>
          <Input className="h-8 min-w-48 flex-1" maxLength={500} value={note} onChange={(e) => setNote(e.target.value)} placeholder={t("fit.note")} aria-label={t("fit.note")} />
          <Button size="sm" type="submit" disabled={save.isPending}>
            {t("common.save")}
          </Button>
          <Button size="sm" type="button" variant="ghost" onClick={() => setEditing(false)}>
            {t("common.cancel")}
          </Button>
          {save.isError && <span role="alert" className="w-full text-xs text-danger">{save.error.message}</span>}
        </form>
      )}
    </li>
  );
}
