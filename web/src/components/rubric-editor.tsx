import { useMutation, useQueryClient } from "@tanstack/react-query";
import { ArrowDown, ArrowUp, Plus, Trash2 } from "lucide-react";
import { cloneElement, useEffect, useId, useState, type ReactElement } from "react";
import { useTranslation } from "react-i18next";
import { api, ApiError, call } from "@/api/client";
import type { JobDetail } from "@/api/jobs";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { HelpButton } from "@/help/help-button";
import { Input, Select } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  blankCriterion,
  changeKind,
  criterionErrors,
  EDUCATION_LEVELS,
  fromServer,
  KINDS,
  LANGUAGE_LEVELS,
  moveCriterion,
  nextId,
  parseList,
  removeCriterion,
  setKnockout,
  totalWeight,
  updateCriterion,
  WEIGHTS,
  type Criterion,
  type Kind,
  type Rubric,
} from "@/lib/rubric";

/** Rubric builder (doc 04 §6). Saves a new version; a save based on an old version is refused by the server. */
export function RubricEditor({ job, canEdit }: { job: JobDetail; canEdit: boolean }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [rubric, setRubric] = useState<Rubric>(() => fromServer(job.rubric));
  const [base, setBase] = useState(Number(job.rubricVersion));
  const [dirty, setDirty] = useState(false);
  const [error, setError] = useState<ApiError | Error | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  // Follow the server when nothing is being edited here (e.g. after another tab saved).
  useEffect(() => {
    if (!dirty) {
      setRubric(fromServer(job.rubric));
      setBase(Number(job.rubricVersion));
    }
  }, [job.rubric, job.rubricVersion, dirty]);

  const edit = (next: Rubric) => {
    setRubric(next);
    setDirty(true);
    setNotice(null);
  };

  const save = useMutation({
    mutationFn: () => call(() => api.PUT("/api/jobs/{id}/rubric", { params: { path: { id: job.id } }, body: { baseVersion: base, rubric } })),
    onMutate: () => {
      setError(null);
      setNotice(null);
    },
    onSuccess: (saved) => {
      queryClient.setQueryData(["jobs", "detail", job.id], saved);
      setDirty(false);
      setRubric(fromServer(saved.rubric));
      setBase(Number(saved.rubricVersion));
      setNotice(t("jobs.rubric.saved", { version: saved.rubricVersion }));
    },
    onError: (e) => setError(e),
  });

  const reload = async () => {
    setDirty(false);
    setError(null);
    await queryClient.invalidateQueries({ queryKey: ["jobs", "detail", job.id] });
  };

  const fieldErrors = error instanceof ApiError ? error.fieldErrors : {};
  const stale = error instanceof ApiError && error.code === "rubric_stale";
  const readOnly = !canEdit || !job.editable;

  return (
    <Card data-testid="rubric-editor">
      <CardHeader>
        <div className="flex flex-wrap items-baseline justify-between gap-2">
          <CardTitle className="flex items-center gap-1">
            {t("jobs.rubric.title")} <HelpButton topic="job.rubric" label={t("jobs.rubric.title")} />
          </CardTitle>
          <span className="text-xs text-muted-foreground">
            {t("jobs.rubric.version", { version: base })} · {t("jobs.rubric.summary", { count: rubric.criteria.length, weight: totalWeight(rubric) })}
            {dirty && <span className="ms-2 font-medium text-foreground">· {t("jobs.rubric.unsaved")}</span>}
          </span>
        </div>
        <p className="text-sm text-muted-foreground">{t("jobs.rubric.hint")}</p>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {!readOnly && <p className="text-xs text-muted-foreground">{t("jobs.rubric.protected")}</p>}
        {rubric.criteria.length === 0 && <p className="text-sm text-muted-foreground">{t("jobs.rubric.empty")}</p>}
        <ol className="flex flex-col gap-3">
          {rubric.criteria.map((c, i) => (
            <CriterionRow
              key={c.id}
              index={i}
              count={rubric.criteria.length}
              criterion={c}
              knockout={rubric.knockout.includes(c.id)}
              errors={criterionErrors(fieldErrors, i)}
              readOnly={readOnly}
              onChange={(patch) => edit(updateCriterion(rubric, c.id, patch))}
              onKind={(kind) => edit({ ...rubric, criteria: rubric.criteria.map((x) => (x.id === c.id ? changeKind(x, kind) : x)) })}
              onKnockout={(on) => edit(setKnockout(rubric, c.id, on))}
              onMove={(delta) => edit(moveCriterion(rubric, c.id, delta))}
              onRemove={() => edit(removeCriterion(rubric, c.id))}
            />
          ))}
        </ol>
        {fieldErrors["rubric.knockout"] && <Alert>{fieldErrors["rubric.knockout"].join(" ")}</Alert>}
        {error && !stale && Object.keys(fieldErrors).length === 0 && <Alert>{error.message}</Alert>}
        {stale && (
          <Alert>
            {t("jobs.rubric.stale")}{" "}
            <Button variant="link" size="sm" onClick={reload}>
              {t("jobs.rubric.reload")}
            </Button>
          </Alert>
        )}
        {notice && <Alert variant="success">{notice}</Alert>}
        {!readOnly && (
          <div className="flex flex-wrap gap-2">
            <Button variant="outline" onClick={() => edit({ ...rubric, criteria: [...rubric.criteria, blankCriterion("skill", nextId(rubric.criteria))] })}>
              <Plus className="size-4" aria-hidden /> {t("jobs.rubric.add")}
            </Button>
            <Button onClick={() => save.mutate()} disabled={!dirty || save.isPending}>
              {save.isPending ? t("common.saving") : t("jobs.rubric.save")}
            </Button>
          </div>
        )}
        <p className="text-xs text-muted-foreground">{t("jobs.rubric.knockoutHint")}</p>
      </CardContent>
    </Card>
  );
}

function CriterionRow({
  index,
  count,
  criterion: c,
  knockout,
  errors,
  readOnly,
  onChange,
  onKind,
  onKnockout,
  onMove,
  onRemove,
}: {
  index: number;
  count: number;
  criterion: Criterion;
  knockout: boolean;
  errors: Record<string, string>;
  readOnly: boolean;
  onChange: (patch: Partial<Criterion>) => void;
  onKind: (kind: Kind) => void;
  onKnockout: (on: boolean) => void;
  onMove: (delta: -1 | 1) => void;
  onRemove: () => void;
}) {
  const { t } = useTranslation();
  const id = useId();
  const kind = c.kind as Kind;
  const [fieldsText, setFieldsText] = useState((c.fields ?? []).join(", "));

  const control = (name: string, label: string, node: ReactElement<Record<string, unknown>>, wide = false) => (
    <div className={wide ? "flex min-w-48 flex-[2] flex-col gap-1" : "flex min-w-32 flex-1 flex-col gap-1"}>
      <div className="flex items-center gap-1">
        <Label htmlFor={`${id}-${name}`} className="text-xs">
          {label}
        </Label>
        <HelpButton topic={`job.criterion-${name === "value" ? kind : name}`} label={label} />
      </div>
      {cloneElement(node, { id: `${id}-${name}`, disabled: readOnly, "aria-invalid": errors[name] ? true : undefined })}
      {errors[name] && <p className="text-xs text-danger">{errors[name]}</p>}
    </div>
  );

  return (
    <li className="rounded-lg border border-border p-3" data-testid={`criterion-${index}`}>
      <div className="flex flex-wrap items-end gap-3">
        {control(
          "kind",
          t("jobs.rubric.kind"),
          <Select value={kind} onChange={(e) => onKind(e.target.value as Kind)}>
            {KINDS.map((k) => (
              <option key={k} value={k}>
                {t(`jobs.rubric.kinds.${k}`)}
              </option>
            ))}
          </Select>,
        )}
        {(kind === "skill" || kind === "certification" || kind === "language") &&
          control("value", t(`jobs.rubric.value.${kind}`), <Input value={c.value ?? ""} maxLength={100} onChange={(e) => onChange({ value: e.target.value })} />, true)}
        {kind === "years_experience" &&
          control(
            "min",
            t("jobs.rubric.min"),
            <Input type="number" min={0} max={50} step={0.5} value={c.min ?? ""} onChange={(e) => onChange({ min: e.target.value === "" ? null : Number(e.target.value) })} />,
          )}
        {(kind === "education" || kind === "language") &&
          control(
            "minLevel",
            t(`jobs.rubric.minLevel.${kind}`),
            <Select value={c.minLevel ?? ""} onChange={(e) => onChange({ minLevel: e.target.value })}>
              {(kind === "education" ? EDUCATION_LEVELS : LANGUAGE_LEVELS).map((l) => (
                <option key={l} value={l}>
                  {t(kind === "education" ? `jobs.rubric.educationLevels.${l}` : `jobs.rubric.languageLevels.${l}`)}
                </option>
              ))}
            </Select>,
          )}
        {kind === "education" &&
          control(
            "fields",
            t("jobs.rubric.fields"),
            <Input
              value={fieldsText}
              placeholder={t("jobs.rubric.fieldsHint")}
              onChange={(e) => {
                setFieldsText(e.target.value);
                onChange({ fields: parseList(e.target.value) });
              }}
            />,
            true,
          )}
        {kind === "custom" && control("text", t("jobs.rubric.text"), <Input value={c.text ?? ""} maxLength={300} onChange={(e) => onChange({ text: e.target.value })} />, true)}
        {control(
          "importance",
          t("jobs.rubric.importance"),
          <Select value={c.importance} onChange={(e) => onChange({ importance: e.target.value })}>
            <option value="must">{t("jobs.rubric.importances.must")}</option>
            <option value="nice">{t("jobs.rubric.importances.nice")}</option>
          </Select>,
        )}
        {control(
          "weight",
          t("jobs.rubric.weight"),
          <Select value={String(c.weight ?? 1)} onChange={(e) => onChange({ weight: Number(e.target.value) })}>
            {WEIGHTS.map((w) => (
              <option key={w} value={w}>
                {w}
              </option>
            ))}
          </Select>,
        )}
        <label className="flex h-9 items-center gap-2 text-sm">
          <input type="checkbox" checked={knockout} disabled={readOnly || c.importance !== "must"} onChange={(e) => onKnockout(e.target.checked)} />
          {t("jobs.rubric.knockout")}
          <HelpButton topic="job.criterion-knockout" label={t("jobs.rubric.knockout")} />
        </label>
        {!readOnly && (
          <div className="ms-auto flex gap-1">
            <Button size="sm" variant="ghost" aria-label={t("jobs.rubric.up")} disabled={index === 0} onClick={() => onMove(-1)}>
              <ArrowUp className="size-4" aria-hidden />
            </Button>
            <Button size="sm" variant="ghost" aria-label={t("jobs.rubric.down")} disabled={index === count - 1} onClick={() => onMove(1)}>
              <ArrowDown className="size-4" aria-hidden />
            </Button>
            <Button size="sm" variant="ghost" aria-label={t("jobs.rubric.remove")} onClick={onRemove}>
              <Trash2 className="size-4" aria-hidden />
            </Button>
          </div>
        )}
      </div>
      {(errors[""] || errors.id) && <p className="mt-1 text-xs text-danger">{errors[""] ?? errors.id}</p>}
    </li>
  );
}
