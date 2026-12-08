import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { type ReactNode, useState } from "react";
import { useTranslation } from "react-i18next";
import { api, call } from "@/api/client";
import {
  ATTACHMENT_STATUSES,
  type AttachmentStatus,
  failedJobsQuery,
  formatSize,
  PIPELINE_STAGES,
  pipelineAttachmentsQuery,
  pipelineSummaryQuery,
  statusVariant,
  type PipelineAttachmentRow,
} from "@/api/pipeline";
import { requestReindex, searchState, searchStatusQuery } from "@/api/search";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { HelpButton } from "@/help/help-button";
import { Select } from "@/components/ui/input";
import { Table, Td, Th } from "@/components/ui/table";
import { formatDateTime } from "@/lib/forms";

export const Route = createFileRoute("/_app/admin/pipeline")({ component: PipelinePage });

function useRefreshPipeline() {
  const queryClient = useQueryClient();
  return () => queryClient.invalidateQueries({ queryKey: ["admin", "pipeline"] });
}

function PipelinePage() {
  const { t } = useTranslation();
  const summary = useQuery(pipelineSummaryQuery());
  const alerts = Number(summary.data?.infectedUnacknowledged ?? 0);

  return (
    <div className="flex flex-col gap-6">
      <div>
        <h1 className="text-2xl font-semibold">{t("admin.pipeline.title")}</h1>
        <p className="text-sm text-muted-foreground">{t("admin.pipeline.intro")}</p>
      </div>
      {summary.isError && <Alert>{summary.error.message}</Alert>}
      {alerts > 0 && <InfectedAlerts count={alerts} />}
      {summary.data && (
        <Card>
          <CardHeader>
            <CardTitle className="flex items-center gap-1">
            {t("admin.pipeline.stagesTitle")} <HelpButton topic="pipeline.stages" label={t("admin.pipeline.stagesTitle")} />
          </CardTitle>
            <p className="text-sm text-muted-foreground">
              {t("admin.pipeline.documents", { count: Number(summary.data.documents) })} ·{" "}
              {t("admin.pipeline.failedLastHour", { count: Number(summary.data.failedLastHour) })}
            </p>
          </CardHeader>
          <CardContent>
            <Table>
              <thead>
                <tr>
                  <Th>{t("admin.pipeline.stageCol")}</Th>
                  <Th className="text-right">{t("admin.pipeline.pending")}</Th>
                  <Th className="text-right">{t("admin.pipeline.running")}</Th>
                  <Th className="text-right">{t("admin.pipeline.failed")}</Th>
                </tr>
              </thead>
              <tbody>
                {PIPELINE_STAGES.map((kind) => {
                  const s = summary.data.stages.find((x) => x.kind === kind);
                  return (
                    <tr key={kind} data-testid="pipeline-stage">
                      <Td>{t(`admin.pipeline.stage.${kind}`)}</Td>
                      <Td className="text-right tabular-nums">{s?.pending ?? 0}</Td>
                      <Td className="text-right tabular-nums">{s?.running ?? 0}</Td>
                      <Td className="text-right tabular-nums">
                        {Number(s?.failed ?? 0) > 0 ? <Badge variant="unhealthy">{s?.failed}</Badge> : 0}
                      </Td>
                    </tr>
                  );
                })}
              </tbody>
            </Table>
          </CardContent>
        </Card>
      )}
      <SearchIndex />
      <FailedSteps />
      <Attachments counts={summary.data?.attachments} />
    </div>
  );
}

function SearchIndex() {
  const { t } = useTranslation();
  const refresh = useRefreshPipeline();
  const status = useQuery(searchStatusQuery());
  const [notice, setNotice] = useState<string | null>(null);
  const rebuild = useMutation({
    mutationFn: requestReindex,
    onSuccess: () => {
      setNotice(t("admin.pipeline.search.rebuildQueued"));
      void refresh();
    },
  });
  const state = searchState(status.data);
  const variant = state === "ready" ? "healthy" : state === "unavailable" ? "unhealthy" : state === "unknown" ? "neutral" : "degraded";

  return (
    <Card data-testid="search-index">
      <CardHeader>
        <div className="flex items-center justify-between gap-3">
          <CardTitle className="flex items-center gap-1">
            {t("admin.pipeline.search.title")} <HelpButton topic="pipeline.search" label={t("admin.pipeline.search.title")} />
          </CardTitle>
          <Badge variant={variant}>{t(`admin.pipeline.search.state.${state}`)}</Badge>
        </div>
        <p className="text-sm text-muted-foreground">{t("admin.pipeline.search.intro")}</p>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {status.isError && <Alert>{status.error.message}</Alert>}
        {rebuild.isError && <Alert>{rebuild.error.message}</Alert>}
        {notice && <p className="text-sm">{notice}</p>}
        {status.data && (
          <p className="text-sm">
            {status.data.indexedCandidates != null && t("admin.pipeline.search.indexed", { count: Number(status.data.indexedCandidates) })}
            {status.data.indexedCandidates != null && " · "}
            {t("admin.pipeline.search.pending", { count: Number(status.data.pendingChanges) })}
          </p>
        )}
        <div>
          <Button variant="outline" disabled={rebuild.isPending || status.data?.rebuildQueued} onClick={() => rebuild.mutate()}>
            {t("admin.pipeline.search.rebuild")}
          </Button>
        </div>
      </CardContent>
    </Card>
  );
}

function InfectedAlerts({ count }: { count: number }) {
  const { t } = useTranslation();
  const rows = useQuery(pipelineAttachmentsQuery("alerts"));
  const refresh = useRefreshPipeline();
  const [error, setError] = useState<string | null>(null);
  const acknowledge = useMutation({
    mutationFn: (id: string) => call(() => api.POST("/api/admin/pipeline/attachments/{id}/acknowledge", { params: { path: { id } } })),
    onSuccess: refresh,
    onError: (e) => setError(e.message),
  });

  return (
    <Card className="border-danger" data-testid="infected-alerts" role="alert">
      <CardHeader>
        <CardTitle className="flex items-center gap-1 text-danger">
            {t("admin.pipeline.alertsTitle")} <HelpButton topic="pipeline.alerts" label={t("admin.pipeline.alertsTitle")} />
          </CardTitle>
        <p className="text-sm">{t("admin.pipeline.alertCount", { count })}</p>
        <p className="text-sm text-muted-foreground">{t("admin.pipeline.alertsIntro")}</p>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {error && <Alert>{error}</Alert>}
        <AttachmentTable
          rows={rows.data ?? []}
          action={(row) => (
            <Button size="sm" variant="outline" disabled={acknowledge.isPending} onClick={() => acknowledge.mutate(row.id)}>
              {t("admin.pipeline.acknowledge")}
            </Button>
          )}
        />
      </CardContent>
    </Card>
  );
}

function FailedSteps() {
  const { t } = useTranslation();
  const jobs = useQuery(failedJobsQuery());
  const refresh = useRefreshPipeline();
  const [notice, setNotice] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const done = (r: { requeued: number | string }) => {
    setNotice(t("admin.pipeline.requeued", { count: Number(r.requeued) }));
    void refresh();
  };
  const retry = useMutation({
    mutationFn: (id: string) => call(() => api.POST("/api/admin/pipeline/jobs/{id}/retry", { params: { path: { id } } })),
    onSuccess: done,
    onError: (e) => setError(e.message),
  });
  const retryAll = useMutation({
    mutationFn: () => call(() => api.POST("/api/admin/pipeline/jobs/retry-failed")),
    onSuccess: done,
    onError: (e) => setError(e.message),
  });
  const rows = jobs.data ?? [];

  return (
    <Card>
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle className="flex items-center gap-1">
            {t("admin.pipeline.failuresTitle")} <HelpButton topic="pipeline.failures" label={t("admin.pipeline.failuresTitle")} />
          </CardTitle>
            <p className="text-sm text-muted-foreground">{t("admin.pipeline.failuresIntro")}</p>
          </div>
          {rows.length > 1 && (
            <Button variant="outline" disabled={retryAll.isPending} onClick={() => retryAll.mutate()}>
              {t("admin.pipeline.retryAll")}
            </Button>
          )}
        </div>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {notice && (
          <p className="text-sm" role="status">
            {notice}
          </p>
        )}
        {error && <Alert>{error}</Alert>}
        {jobs.isError && <Alert>{jobs.error.message}</Alert>}
        {jobs.isSuccess && rows.length === 0 && <p className="text-sm text-muted-foreground">{t("admin.pipeline.noFailures")}</p>}
        {rows.length > 0 && (
          <Table>
            <thead>
              <tr>
                <Th>{t("admin.pipeline.statusCol")}</Th>
                <Th>{t("admin.pipeline.lastError")}</Th>
                <Th className="text-right">{t("admin.pipeline.attempts")}</Th>
                <Th>{t("admin.pipeline.finishedAt")}</Th>
                <Th />
              </tr>
            </thead>
            <tbody>
              {rows.map((j) => (
                <tr key={j.id} data-testid="failed-job">
                  <Td>{t(`admin.pipeline.stage.${j.kind}`, { defaultValue: j.kind })}</Td>
                  <Td className="max-w-md break-words">{j.lastError ?? "—"}</Td>
                  <Td className="text-right tabular-nums">{j.attempts}</Td>
                  <Td>{formatDateTime(j.finishedAt)}</Td>
                  <Td className="text-right">
                    <Button size="sm" variant="outline" disabled={retry.isPending} onClick={() => retry.mutate(j.id)}>
                      {t("admin.pipeline.retry")}
                    </Button>
                  </Td>
                </tr>
              ))}
            </tbody>
          </Table>
        )}
      </CardContent>
    </Card>
  );
}

function Attachments({ counts }: { counts?: Record<string, number | string> }) {
  const { t } = useTranslation();
  const [status, setStatus] = useState<AttachmentStatus>("Rejected");
  const rows = useQuery(pipelineAttachmentsQuery(status));
  const queryClient = useQueryClient();
  // Files set aside by the document type check (ADR 0027): an Admin can overrule it, or place a held-back letter again.
  const overrule = useMutation({
    mutationFn: ({ id, kind }: { id: string; kind: "treat-as-cv" | "place-again" }) =>
      kind === "treat-as-cv"
        ? call(() => api.POST("/api/admin/pipeline/attachments/{id}/treat-as-cv", { params: { path: { id } } }))
        : call(() => api.POST("/api/admin/pipeline/attachments/{id}/place-again", { params: { path: { id } } })),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ["admin", "pipeline"] }),
  });
  const action =
    status === "Ignored"
      ? (row: PipelineAttachmentRow) =>
          row.rejectReason === "NotCv" ? (
            <Button size="sm" variant="outline" disabled={overrule.isPending} onClick={() => overrule.mutate({ id: row.id, kind: "treat-as-cv" })}>
              {t("admin.pipeline.treatAsCv")}
            </Button>
          ) : row.rejectReason === "CvDisputed" ? (
            <Button size="sm" variant="outline" disabled={overrule.isPending} onClick={() => overrule.mutate({ id: row.id, kind: "place-again" })}>
              {t("admin.pipeline.placeAgain")}
            </Button>
          ) : null
      : undefined;

  return (
    <Card data-help-scope>
      <CardHeader>
        <div className="flex flex-wrap items-center justify-between gap-3">
          <CardTitle className="flex items-center gap-1">
            {t("admin.pipeline.attachmentsTitle")} <HelpButton topic="pipeline.attachments" label={t("admin.pipeline.attachmentsTitle")} />
          </CardTitle>
          <label className="flex items-center gap-2 text-sm">
            {t("admin.pipeline.filter")}
            <Select value={status} onChange={(e) => setStatus(e.target.value as AttachmentStatus)} aria-label={t("admin.pipeline.filter")}>
              {ATTACHMENT_STATUSES.map((s) => (
                <option key={s} value={s}>
                  {t(`admin.pipeline.status.${s}`)} ({counts?.[s] ?? 0})
                </option>
              ))}
            </Select>
          </label>
        </div>
      </CardHeader>
      <CardContent>
        {rows.isError && <Alert>{rows.error.message}</Alert>}
        {overrule.isError && <Alert>{overrule.error.message}</Alert>}
        {rows.isSuccess && rows.data.length === 0 && <p className="text-sm text-muted-foreground">{t("admin.pipeline.noAttachments")}</p>}
        {rows.data && rows.data.length > 0 && <AttachmentTable rows={rows.data} action={action} />}
      </CardContent>
    </Card>
  );
}

function AttachmentTable({ rows, action }: { rows: PipelineAttachmentRow[]; action?: (row: PipelineAttachmentRow) => ReactNode }) {
  const { t } = useTranslation();
  return (
    <Table>
      <thead>
        <tr>
          <Th>{t("admin.pipeline.file")}</Th>
          <Th>{t("admin.pipeline.statusCol")}</Th>
          <Th>{t("admin.pipeline.message")}</Th>
          <Th>{t("admin.pipeline.received")}</Th>
          <Th className="text-right">{t("admin.pipeline.size")}</Th>
          {action && <Th />}
        </tr>
      </thead>
      <tbody>
        {rows.map((a) => (
          <tr key={a.id} data-testid="pipeline-attachment">
            <Td className="max-w-xs break-words">{a.fileName ?? t("admin.pipeline.unnamed")}</Td>
            <Td>
              <div className="flex flex-col gap-1">
                <Badge variant={statusVariant(a.status)}>{t(`admin.pipeline.status.${a.status}`, { defaultValue: a.status })}</Badge>
                {a.rejectReason && (
                  <span className="text-xs text-muted-foreground">
                    {t(`admin.pipeline.rejectReason.${a.rejectReason}`, { defaultValue: a.rejectReason })}
                  </span>
                )}
                {a.error && !a.rejectReason && <span className="text-xs text-muted-foreground">{a.error}</span>}
                {a.alertAcknowledgedAt && (
                  <span className="text-xs text-muted-foreground">
                    {t("admin.pipeline.acknowledged", { at: formatDateTime(a.alertAcknowledgedAt) })}
                  </span>
                )}
              </div>
            </Td>
            <Td className="max-w-xs break-words">
              <div className="text-sm">{a.subject || t("admin.pipeline.noSubject")}</div>
              {a.from && <div className="text-xs text-muted-foreground">{a.from}</div>}
            </Td>
            <Td>{formatDateTime(a.receivedAt)}</Td>
            <Td className="text-right tabular-nums">{formatSize(a.declaredSize)}</Td>
            {action && <Td className="text-right">{action(a)}</Td>}
          </tr>
        ))}
      </tbody>
    </Table>
  );
}
