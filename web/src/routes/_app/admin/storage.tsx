import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { api, call, type Schemas } from "@/api/client";
import { Field } from "@/components/field";
import { isCancelled, useStepUp } from "@/components/step-up";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input, Select } from "@/components/ui/input";
import { Table, Td, Th } from "@/components/ui/table";
import { HelpButton } from "@/help/help-button";
import { applyServerErrors, formatBytes, formatDateTime } from "@/lib/forms";

/** Admin → Storage (doc 03 §8): bytes per tier, savings from compression, the last nightly pass and the lifecycle policy. */
export const Route = createFileRoute("/_app/admin/storage")({ component: StoragePage });

type Report = Schemas["StorageReport"];

const storageQuery = () => ({
  queryKey: ["admin", "storage"],
  queryFn: () => call(() => api.GET("/api/admin/storage")),
});

function StoragePage() {
  const { t } = useTranslation();
  const report = useQuery(storageQuery());
  return (
    <div className="flex flex-col gap-6">
      <div>
        <h1 className="text-2xl font-semibold">{t("admin.storage.title")}</h1>
        <p className="text-sm text-muted-foreground">{t("admin.storage.intro")}</p>
      </div>
      {report.isError && <Alert>{report.error.message}</Alert>}
      {report.data && <Usage report={report.data} />}
      {report.data && <Policy report={report.data} />}
    </div>
  );
}

function Usage({ report: r }: { report: Report }) {
  const { t } = useTranslation();
  const run = r.lastRun;
  return (
    <Card data-testid="storage-usage">
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
          {t("admin.storage.usage")} <HelpButton topic="storage.tiers" label={t("admin.storage.usage")} />
        </CardTitle>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        <Table>
          <thead>
            <tr>
              <Th>{t("admin.storage.tier")}</Th>
              <Th className="text-end">{t("admin.storage.files")}</Th>
              <Th className="text-end">{t("admin.storage.originalSize")}</Th>
              <Th className="text-end">{t("admin.storage.storedSize")}</Th>
            </tr>
          </thead>
          <tbody>
            {r.tiers.map((x) => (
              <tr key={x.tier} data-testid={`tier-${x.tier}`}>
                <Td>{t(`admin.storage.tiers.${x.tier}`)}</Td>
                <Td className="text-end tabular-nums">{Number(x.files).toLocaleString()}</Td>
                <Td className="text-end tabular-nums">{formatBytes(Number(x.originalBytes))}</Td>
                <Td className="text-end tabular-nums">{formatBytes(Number(x.storedBytes))}</Td>
              </tr>
            ))}
          </tbody>
        </Table>
        <p className="flex items-center gap-1 text-sm" data-testid="storage-savings">
          {t("admin.storage.savings", {
            stored: formatBytes(Number(r.storedBytes)),
            original: formatBytes(Number(r.originalBytes)),
            percent: Math.round(Number(r.savingsRatio) * 100),
          })}
          <HelpButton topic="storage.savings" label={t("admin.storage.savingsLabel")} />
        </p>
        <div className="flex items-start gap-1 text-sm" data-testid="storage-last-run">
          <span>
            {run
              ? t(run.finishedAt ? "admin.storage.lastRun" : "admin.storage.running", {
                  at: formatDateTime(run.finishedAt ?? run.startedAt),
                  archived: run.archived,
                  purged: run.purged,
                })
              : t("admin.storage.neverRun")}
            {run && (Number(run.missing) > 0 || Number(run.failed) > 0) && (
              <span className="text-danger"> {t("admin.storage.problems", { missing: run.missing, failed: run.failed })}</span>
            )}
          </span>
          <HelpButton topic="storage.lastRun" label={t("admin.storage.lastRunLabel")} />
        </div>
      </CardContent>
    </Card>
  );
}

type Form = { mode: "KeepCompressed" | "PurgeFiles"; archiveAfterMonths: number; purgeAfterMonths: number; keepSanitizedPdfWhenPurging: boolean };

function Policy({ report: r }: { report: Report }) {
  const { t } = useTranslation();
  const stepUp = useStepUp();
  const queryClient = useQueryClient();
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);
  const form = useForm<Form>({
    defaultValues: {
      mode: r.lifecycle.mode as Form["mode"],
      archiveAfterMonths: Number(r.lifecycle.archiveAfterMonths),
      purgeAfterMonths: Number(r.lifecycle.purgeAfterMonths),
      keepSanitizedPdfWhenPurging: r.lifecycle.keepSanitizedPdfWhenPurging,
    },
  });
  const mode = form.watch("mode");
  const save = useMutation({
    mutationFn: (v: Form) =>
      stepUp(() =>
        call(() =>
          api.PUT("/api/admin/storage/lifecycle", {
            body: { ...v, archiveAfterMonths: Number(v.archiveAfterMonths), purgeAfterMonths: Number(v.purgeAfterMonths) },
          }),
        ),
      ),
    onMutate: () => setMessage(null),
    onSuccess: (next) => {
      queryClient.setQueryData(["admin", "storage"], next);
      setMessage({ ok: true, text: t("admin.storage.saved") });
    },
    onError: (e) => {
      if (isCancelled(e)) return;
      const text = applyServerErrors(e, form.setError, ["archiveAfterMonths", "purgeAfterMonths", "mode"]);
      setMessage(text ? { ok: false, text } : null);
    },
  });
  const errors = form.formState.errors;

  return (
    <Card>
      <CardHeader>
        <CardTitle>{t("admin.storage.policy")}</CardTitle>
        <p className="text-sm text-muted-foreground">{t("admin.storage.policyIntro")}</p>
      </CardHeader>
      <CardContent>
        <form className="flex max-w-xl flex-col gap-4" onSubmit={form.handleSubmit((v) => save.mutate(v))} noValidate>
          <Field help="storage.mode" label={t("admin.storage.mode")}>
            <Select {...form.register("mode")} data-testid="lifecycle-mode">
              <option value="KeepCompressed">{t("admin.storage.modes.KeepCompressed")}</option>
              <option value="PurgeFiles">{t("admin.storage.modes.PurgeFiles")}</option>
            </Select>
          </Field>
          <Field help="storage.archiveAfterMonths" label={t("admin.storage.archiveAfterMonths")} error={errors.archiveAfterMonths?.message}>
            <Input type="number" min={1} max={600} {...form.register("archiveAfterMonths")} />
          </Field>
          {mode === "PurgeFiles" && (
            <>
              <Alert variant="info" data-testid="purge-warning">{t("admin.storage.purgeWarning")}</Alert>
              <Field help="storage.purgeAfterMonths" label={t("admin.storage.purgeAfterMonths")} error={errors.purgeAfterMonths?.message}>
                <Input type="number" min={1} max={600} {...form.register("purgeAfterMonths")} data-testid="lifecycle-purge-months" />
              </Field>
              <Field help="storage.keepSanitized" label={t("admin.storage.keepSanitized")}>
                <label className="flex items-center gap-2 text-sm">
                  <input type="checkbox" {...form.register("keepSanitizedPdfWhenPurging")} />
                  {t("admin.storage.keepSanitizedHint")}
                </label>
              </Field>
            </>
          )}
          {message && <Alert variant={message.ok ? "success" : undefined}>{message.text}</Alert>}
          <div>
            <Button type="submit" disabled={save.isPending} data-testid="lifecycle-save">
              {t("common.save")}
            </Button>
          </div>
        </form>
      </CardContent>
    </Card>
  );
}
