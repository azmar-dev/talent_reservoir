import { zodResolver } from "@hookform/resolvers/zod";
import { useState } from "react";
import { useForm, useWatch } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { dateOnly, EMPLOYMENT_TYPES, fromDateInput, SENIORITIES, type JobDetail, type JobRequest } from "@/api/jobs";
import { Field } from "@/components/field";
import { HelpButton } from "@/help/help-button";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Input, Select, Textarea } from "@/components/ui/input";
import { applyServerErrors } from "@/lib/forms";

const FIELDS = ["title", "department", "location", "employmentType", "seniority", "descriptionMd", "requirementsMd", "opensAt", "closesAt", "legacyAliases"] as const;

function useSchema() {
  const { t } = useTranslation();
  return z
    .object({
      title: z.string().trim().min(1, t("validation.required")).max(200),
      department: z.string().max(100),
      location: z.string().max(100),
      employmentType: z.string(),
      seniority: z.string(),
      descriptionMd: z.string().max(20_000),
      requirementsMd: z.string().max(20_000),
      opensAt: z.string(),
      closesAt: z.string(),
      legacyAliases: z.string().max(12_000),
      legacy: z.boolean(),
    })
    .refine((v) => !v.opensAt || !v.closesAt || v.closesAt >= v.opensAt, { path: ["closesAt"], message: t("validation.closesAfterOpens") })
    .refine((v) => !v.legacy || (v.opensAt && v.closesAt), { path: ["opensAt"], message: t("validation.legacyDates") });
}

export type JobFormValues = z.infer<ReturnType<typeof useSchema>>;

export function toRequest(v: JobFormValues): JobRequest & { legacy: boolean } {
  const text = (s: string) => (s.trim() ? s : null);
  return {
    title: v.title.trim(),
    department: text(v.department),
    location: text(v.location),
    employmentType: (v.employmentType || null) as JobRequest["employmentType"],
    seniority: (v.seniority || null) as JobRequest["seniority"],
    descriptionMd: text(v.descriptionMd),
    requirementsMd: text(v.requirementsMd),
    opensAt: fromDateInput(v.opensAt),
    closesAt: fromDateInput(v.closesAt),
    legacyAliases: v.legacyAliases
      .split("\n")
      .map((a) => a.trim())
      .filter(Boolean),
    legacy: v.legacy,
  };
}

function initialValues(job?: JobDetail): JobFormValues {
  return {
    title: job?.title ?? "",
    department: job?.department ?? "",
    location: job?.location ?? "",
    employmentType: job?.employmentType ?? "",
    seniority: job?.seniority ?? "",
    descriptionMd: job?.descriptionMd ?? "",
    requirementsMd: job?.requirementsMd ?? "",
    opensAt: dateOnly(job?.opensAt),
    closesAt: dateOnly(job?.closesAt),
    legacyAliases: (job?.legacyAliases ?? []).join("\n"),
    legacy: job?.isLegacy ?? false,
  };
}

/** Job details form, shared by "New job" (with the legacy option) and the job page. */
export function JobForm({
  job,
  disabled,
  submitLabel,
  onSubmit,
}: {
  job?: JobDetail;
  disabled?: boolean;
  submitLabel: string;
  onSubmit: (body: ReturnType<typeof toRequest>) => Promise<unknown>;
}) {
  const { t } = useTranslation();
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const form = useForm<JobFormValues>({ resolver: zodResolver(useSchema()), values: initialValues(job), resetOptions: { keepDirtyValues: true } });
  const legacy = useWatch({ control: form.control, name: "legacy" });
  const errors = form.formState.errors;

  const submit = form.handleSubmit(async (v) => {
    setError(null);
    setNotice(null);
    try {
      await onSubmit(toRequest(v));
      if (job) setNotice(t("jobs.saved"));
      form.reset(v);
    } catch (e) {
      setError(applyServerErrors(e, form.setError, FIELDS));
    }
  });

  return (
    <form className="flex flex-col gap-4" noValidate onSubmit={submit}>
      <fieldset disabled={disabled || form.formState.isSubmitting} className="grid gap-4 md:grid-cols-2">
        <div className="md:col-span-2">
          <Field help="job.title" label={t("jobs.fields.title")} error={errors.title?.message}>
            <Input autoComplete="off" {...form.register("title")} />
          </Field>
        </div>
        <Field help="job.department" label={t("jobs.fields.department")} error={errors.department?.message}>
          <Input {...form.register("department")} />
        </Field>
        <Field help="job.location" label={t("jobs.fields.location")} error={errors.location?.message}>
          <Input {...form.register("location")} />
        </Field>
        <Field help="job.employmentType" label={t("jobs.fields.employmentType")}>
          <Select {...form.register("employmentType")}>
            <option value="">{t("jobs.employmentType.none")}</option>
            {EMPLOYMENT_TYPES.map((e) => (
              <option key={e} value={e}>
                {t(`jobs.employmentType.${e}`)}
              </option>
            ))}
          </Select>
        </Field>
        <Field help="job.seniority" label={t("jobs.fields.seniority")}>
          <Select {...form.register("seniority")}>
            <option value="">{t("jobs.seniority.none")}</option>
            {SENIORITIES.map((s) => (
              <option key={s} value={s}>
                {t(`jobs.seniority.${s}`)}
              </option>
            ))}
          </Select>
        </Field>
        <div className="md:col-span-2">
          <Field help="job.description" label={t("jobs.fields.description")} hint={t("jobs.fields.descriptionHint")} error={errors.descriptionMd?.message}>
            <Textarea rows={6} {...form.register("descriptionMd")} />
          </Field>
        </div>
        <div className="md:col-span-2">
          <Field help="job.requirements" label={t("jobs.fields.requirements")} hint={t("jobs.fields.requirementsHint")} error={errors.requirementsMd?.message}>
            <Textarea rows={5} {...form.register("requirementsMd")} />
          </Field>
        </div>
        {!job && (
          <label className="flex items-start gap-2 text-sm md:col-span-2">
            <input type="checkbox" className="mt-1" {...form.register("legacy")} />
            <span>
              <span className="flex items-center gap-1 font-medium">
                {t("jobs.fields.legacy")} <HelpButton topic="job.legacy" label={t("jobs.fields.legacy")} />
              </span>
              <span className="block text-xs text-muted-foreground">{t("jobs.fields.legacyHint")}</span>
            </span>
          </label>
        )}
        <Field help="job.opensAt" label={t("jobs.fields.opensAt")} error={errors.opensAt?.message}>
          <Input type="date" {...form.register("opensAt")} />
        </Field>
        <Field help="job.closesAt" label={t("jobs.fields.closesAt")} error={errors.closesAt?.message}>
          <Input type="date" {...form.register("closesAt")} />
        </Field>
        {(legacy || job) && (
          <div className="md:col-span-2">
            <Field help="job.aliases" label={t("jobs.fields.aliases")} hint={t("jobs.fields.aliasesHint")} error={errors.legacyAliases?.message}>
              <Textarea rows={3} {...form.register("legacyAliases")} />
            </Field>
          </div>
        )}
      </fieldset>
      {error && <Alert>{error}</Alert>}
      {notice && <Alert variant="success">{notice}</Alert>}
      {!disabled && (
        <div>
          <Button type="submit" disabled={form.formState.isSubmitting}>
            {form.formState.isSubmitting ? t("common.saving") : submitLabel}
          </Button>
        </div>
      )}
    </form>
  );
}
