import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link } from "@tanstack/react-router";
import { Pause, Play, Sparkles } from "lucide-react";
import { useMemo, useState } from "react";
import { useTranslation } from "react-i18next";
import { api, call } from "@/api/client";
import {
  backlogQuery,
  type BacklogOverview,
  clustersQuery,
  type ClusterRow,
  mapCluster,
  pauseBacklog,
  requestAttribution,
  roughDuration,
  startBacklog,
  timeSpanSeconds,
  titleCase,
} from "@/api/backlog";
import { jobsQuery } from "@/api/jobs";
import { ShortDate } from "@/components/candidate-bits";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { HelpButton } from "@/help/help-button";
import { Select } from "@/components/ui/input";
import { Table, Td, Th } from "@/components/ui/table";

/**
 * Admin → Backlog (doc 03 §7, ADR 0015): the estimate before starting, progress while it runs, subject clusters to
 * map to jobs (legacy or existing), and AI attribution for what the clusters do not cover.
 */
export const Route = createFileRoute("/_app/admin/backlog")({ component: BacklogPage });

const money = (usd: number | string | null | undefined) =>
  usd === null || usd === undefined ? "—" : new Intl.NumberFormat(undefined, { style: "currency", currency: "USD", minimumFractionDigits: 2 }).format(Number(usd));

function BacklogPage() {
  const { t } = useTranslation();
  const overview = useQuery(backlogQuery());
  const o = overview.data;
  return (
    <div className="flex flex-col gap-6">
      <div>
        <h1 className="text-2xl font-semibold">{t("backlog.title")}</h1>
        <p className="mt-1 text-sm text-muted-foreground">{t("backlog.intro")}</p>
      </div>
      {overview.isError && <Alert>{overview.error.message}</Alert>}
      {o && (
        <>
          <ImportCard o={o} />
          <ResultsCard o={o} />
          <ClustersCard />
          <AttributionCard o={o} />
        </>
      )}
    </div>
  );
}

function ImportCard({ o }: { o: BacklogOverview }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const refresh = () => queryClient.invalidateQueries({ queryKey: ["backlog"] });
  const start = useMutation({ mutationFn: startBacklog, onSuccess: refresh });
  const pause = useMutation({ mutationFn: pauseBacklog, onSuccess: refresh });
  const [confirming, setConfirming] = useState(false);
  const status = o.status as "NotStarted" | "Running" | "Paused";
  const withCvs = Number(o.withCvs);
  const processed = Number(o.processed);
  const percent = withCvs === 0 ? 0 : Math.round((processed / withCvs) * 100);
  const extraction = o.extraction;
  const duration = timeSpanSeconds(o.duration);
  const eta = timeSpanSeconds(o.eta);

  return (
    <Card data-testid="backlog-import">
      <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
        <CardTitle className="flex items-center gap-1">
            {t("backlog.import.title")} <HelpButton topic="backlog.import" label={t("backlog.import.title")} />
          </CardTitle>
        <Badge variant={status === "Running" ? "healthy" : status === "Paused" ? "degraded" : "neutral"} data-testid="backlog-status">
          {t(`backlog.status.${status}`)}
        </Badge>
      </CardHeader>
      <CardContent className="flex flex-col gap-4 text-sm">
        {o.sources.filter((s) => Number(s.messages) > 0 || s.backfillBefore).length > 0 ? (
          <Table>
            <thead>
              <tr>
                <Th>{t("backlog.import.source")}</Th>
                <Th>{t("backlog.import.mode")}</Th>
                <Th>{t("backlog.import.before")}</Th>
                <Th className="text-end">{t("backlog.import.emails")}</Th>
                <Th>{t("backlog.import.oldest")}</Th>
              </tr>
            </thead>
            <tbody>
              {o.sources.map((s) => (
                <tr key={s.id}>
                  <Td>{s.name}</Td>
                  <Td>{t(`backlog.mode.${s.mode}`, { defaultValue: s.mode })}</Td>
                  <Td>
                    <ShortDate iso={s.backfillBefore} />
                  </Td>
                  <Td className="text-end tabular-nums">{String(s.messages)}</Td>
                  <Td>
                    <ShortDate iso={s.oldest} />
                  </Td>
                </tr>
              ))}
            </tbody>
          </Table>
        ) : (
          <p className="text-muted-foreground">{t("backlog.import.noSources")}</p>
        )}

        <dl className="grid gap-3 sm:grid-cols-4" data-testid="backlog-estimate">
          <Fact label={t("backlog.import.withCvs")} value={String(o.withCvs)} />
          <Fact label={t("backlog.import.cvsWaiting")} value={String(o.cvsWaiting)} />
          <Fact
            label={extraction.batch ? t("backlog.import.costBatch") : t("backlog.import.cost")}
            value={extraction.costUsd === null || extraction.costUsd === undefined ? t("backlog.import.noProvider") : `≈ ${money(extraction.costUsd)}`}
            hint={extraction.provider ? t(`backlog.import.basis.${extraction.basis}`, { provider: extraction.provider, model: extraction.model }) : undefined}
          />
          <Fact label={t("backlog.import.time")} value={status === "Running" && eta !== null ? roughDuration(eta, t) : `≈ ${roughDuration(duration, t)}`}
            hint={extraction.batch ? t("backlog.import.batchHint") : undefined} />
        </dl>

        {status !== "NotStarted" && (
          <div className="flex flex-col gap-1" data-testid="backlog-progress">
            <div className="h-2 w-full overflow-hidden rounded bg-muted" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent}>
              <div className="h-full bg-primary transition-all" style={{ width: `${percent}%` }} />
            </div>
            <p className="text-muted-foreground">
              {t("backlog.import.progress", { processed, total: withCvs, percent })}
              {o.perHour !== null && o.perHour !== undefined && ` · ${t("backlog.import.rate", { count: Math.round(Number(o.perHour)) })}`}
              {` · ${t("backlog.import.spent", { amount: money(o.spentUsd) })}`}
              {Number(o.awaitingAi) > 0 && ` · ${t("backlog.import.awaitingAi", { count: Number(o.awaitingAi) })}`}
            </p>
          </div>
        )}

        <div className="flex flex-wrap items-center gap-2">
          {status === "Running" ? (
            <Button variant="outline" onClick={() => pause.mutate()} disabled={pause.isPending}>
              <Pause className="size-4" aria-hidden /> {t("backlog.import.pause")}
            </Button>
          ) : confirming ? (
            <>
              <span>{t("backlog.import.confirm", { cost: money(extraction.costUsd) })}</span>
              <Button onClick={() => start.mutate(undefined, { onSettled: () => setConfirming(false) })} disabled={start.isPending}>
                {t("backlog.import.confirmYes")}
              </Button>
              <Button variant="ghost" onClick={() => setConfirming(false)}>
                {t("common.cancel")}
              </Button>
            </>
          ) : (
            <Button onClick={() => setConfirming(true)} disabled={withCvs === 0}>
              <Play className="size-4" aria-hidden /> {status === "Paused" ? t("backlog.import.resume") : t("backlog.import.start")}
            </Button>
          )}
          <span className="text-xs text-muted-foreground">{t("backlog.import.liveNote")}</span>
        </div>
        {(start.isError || pause.isError) && <Alert>{(start.error ?? pause.error)?.message}</Alert>}
      </CardContent>
    </Card>
  );
}

function Fact({ label, value, hint }: { label: string; value: string; hint?: string }) {
  return (
    <div className="rounded-md border border-border p-3">
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className="text-lg font-semibold tabular-nums">{value}</dd>
      {hint && <dd className="text-xs text-muted-foreground">{hint}</dd>}
    </div>
  );
}

function ResultsCard({ o }: { o: BacklogOverview }) {
  const { t } = useTranslation();
  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
            {t("backlog.results.title")} <HelpButton topic="backlog.results" label={t("backlog.results.title")} />
          </CardTitle>
      </CardHeader>
      <CardContent>
        <dl className="grid gap-3 text-sm sm:grid-cols-4" data-testid="backlog-results">
          <Fact label={t("backlog.results.applications")} value={String(o.applications)} />
          <Fact label={t("backlog.results.attributed")} value={String(o.attributed)} />
          <Fact label={t("backlog.results.unassigned")} value={String(o.unassigned)} hint={t("backlog.results.noRole", { count: Number(o.noRoleInSubject) })} />
          <Fact label={t("backlog.results.suggested")} value={String(o.suggested)} />
        </dl>
        <p className="mt-3 text-sm">
          <Link to="/inbox/unassigned" search={{ filter: "Backlog" }} className="text-primary hover:underline">
            {t("backlog.results.openInbox")}
          </Link>
          {Number(o.suggested) > 0 && (
            <>
              {" · "}
              <Link to="/inbox/unassigned" search={{ filter: "Suggested" }} className="text-primary hover:underline">
                {t("backlog.results.reviewSuggestions")}
              </Link>
            </>
          )}
        </p>
      </CardContent>
    </Card>
  );
}

function ClustersCard() {
  const { t } = useTranslation();
  const clusters = useQuery(clustersQuery());
  const jobsList = useQuery(jobsQuery(undefined, ""));
  const jobs = useMemo(() => (jobsList.data ?? []).filter((j) => j.status !== "Archived" && j.status !== "Draft"), [jobsList.data]);
  // Kept here: the mapped cluster leaves the list as soon as it refreshes.
  const [mapped, setMapped] = useState<{ label: string; applications: number; messages: number; remaining: number } | null>(null);
  return (
    <Card data-help-scope>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
            {t("backlog.clusters.title")} <HelpButton topic="backlog.clusters" label={t("backlog.clusters.title")} />
          </CardTitle>
        <p className="text-sm text-muted-foreground">{t("backlog.clusters.intro")}</p>
      </CardHeader>
      <CardContent>
        {mapped && (
          <p role="status" className="mb-3 rounded-md border border-border bg-muted/40 p-2 text-sm" data-testid="backlog-mapped">
            {t("backlog.clusters.mapped", { label: mapped.label, applications: mapped.applications, messages: mapped.messages })}
            {mapped.remaining > 0 && ` ${t("backlog.clusters.remaining", { count: mapped.remaining })}`}
          </p>
        )}
        {clusters.isPending && <p className="text-sm text-muted-foreground">{t("common.loading")}</p>}
        {clusters.isError && <Alert>{clusters.error.message}</Alert>}
        {clusters.data?.length === 0 && <p className="text-sm text-muted-foreground">{t("backlog.clusters.none")}</p>}
        <ul className="flex flex-col divide-y divide-border">
          {clusters.data?.map((c) => (
            <Cluster key={c.id} cluster={c} jobs={jobs} onMapped={(r) => setMapped({ label: c.label, applications: Number(r.applications), messages: Number(r.messages), remaining: Number(r.remaining ?? 0) })} />
          ))}
        </ul>
      </CardContent>
    </Card>
  );
}

function Cluster({
  cluster,
  jobs,
  onMapped,
}: {
  cluster: ClusterRow;
  jobs: { id: string; title: string; code: string }[];
  onMapped: (r: { applications: number | string; messages: number | string; remaining?: number | string }) => void;
}) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [jobId, setJobId] = useState(cluster.suggestedJobId ?? "");
  const [left, setLeft] = useState<Set<string>>(new Set()); // members the admin unticked
  const keys = cluster.members.map((m) => m.key).filter((k) => !left.has(k));
  const refresh = async () => {
    await queryClient.invalidateQueries({ queryKey: ["backlog"] });
    await queryClient.invalidateQueries({ queryKey: ["inbox"] });
    await queryClient.invalidateQueries({ queryKey: ["jobs"] });
  };
  const done = async (r: { applications: number | string; messages: number | string; remaining?: number | string }) => {
    onMapped(r);
    await refresh();
  };
  const map = useMutation({ mutationFn: (target: string) => mapCluster(keys, target), onSuccess: done });
  // A legacy job named after the cluster and covering its dates, then the cluster mapped to it.
  const createAndMap = useMutation({
    mutationFn: async () => {
      const job = await call(() =>
        api.POST("/api/jobs", {
          body: {
            title: titleCase(cluster.label).slice(0, 200), department: null, location: null, employmentType: null, seniority: null,
            descriptionMd: null, requirementsMd: null, opensAt: cluster.first, closesAt: cluster.last, legacyAliases: [], legacy: true,
          },
        }),
      );
      return mapCluster(keys, job.id);
    },
    onSuccess: done,
  });
  const error = map.error ?? createAndMap.error;

  return (
    <li className="flex flex-col gap-2 py-3" data-testid="backlog-cluster">
      <div className="flex flex-wrap items-baseline gap-2">
        <span className="font-medium">{cluster.label}</span>
        <span className="text-sm text-muted-foreground">
          {t("backlog.clusters.emails", { count: Number(cluster.emails) })} · <ShortDate iso={cluster.first} /> – <ShortDate iso={cluster.last} />
        </span>
      </div>
      {cluster.members.length > 1 && (
        <details className="text-sm">
          <summary className="cursor-pointer text-muted-foreground">{t("backlog.clusters.members", { count: cluster.members.length })}</summary>
          <ul className="mt-2 flex flex-wrap gap-x-4 gap-y-1">
            {cluster.members.map((m) => (
              <li key={m.key}>
                <label className="flex items-center gap-1">
                  <input
                    type="checkbox"
                    checked={!left.has(m.key)}
                    onChange={() =>
                      setLeft((s) => {
                        const next = new Set(s);
                        if (next.has(m.key)) next.delete(m.key);
                        else next.add(m.key);
                        return next;
                      })
                    }
                  />
                  {m.key} <span className="text-muted-foreground">({String(m.emails)})</span>
                </label>
              </li>
            ))}
          </ul>
        </details>
      )}
      <div className="flex flex-wrap items-center gap-2">
          <Select className="h-8 w-72" value={jobId} onChange={(e) => setJobId(e.target.value)} aria-label={t("backlog.clusters.jobFor", { label: cluster.label })}>
            <option value="">{t("candidates.pickJob")}</option>
            {jobs.map((j) => (
              <option key={j.id} value={j.id}>
                {j.title} · {j.code}
              </option>
            ))}
          </Select>
          <Button size="sm" disabled={!jobId || keys.length === 0 || map.isPending} onClick={() => map.mutate(jobId)}>
            {t("backlog.clusters.map")}
          </Button>
          <Button size="sm" variant="outline" disabled={keys.length === 0 || createAndMap.isPending} onClick={() => createAndMap.mutate()}>
            {t("backlog.clusters.createLegacy")}
          </Button>
      </div>
      {error && <span role="alert" className="text-sm text-danger">{error.message}</span>}
    </li>
  );
}

function AttributionCard({ o }: { o: BacklogOverview }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const request = useMutation({ mutationFn: requestAttribution, onSuccess: () => queryClient.invalidateQueries({ queryKey: ["backlog"] }) });
  const a = o.attribution;
  const calls = Number(a.calls);
  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
            {t("backlog.ai.title")} <HelpButton topic="backlog.ai" label={t("backlog.ai.title")} />
          </CardTitle>
        <p className="text-sm text-muted-foreground">{t("backlog.ai.intro")}</p>
      </CardHeader>
      <CardContent className="flex flex-col gap-3 text-sm">
        {!a.provider ? (
          <Alert>
            {t("backlog.ai.noProvider")}{" "}
            <Link to="/admin/ai" className="underline">
              {t("nav.ai")}
            </Link>
          </Alert>
        ) : (
          <p>{t("backlog.ai.estimate", { count: calls, cost: money(a.costUsd), provider: a.provider, model: a.model })}</p>
        )}
        <div className="flex flex-wrap items-center gap-2">
          <Button onClick={() => request.mutate()} disabled={!a.provider || calls === 0 || request.isPending}>
            <Sparkles className="size-4" aria-hidden /> {t("backlog.ai.start")}
          </Button>
          {o.status !== "Running" && calls > 0 && <span className="text-xs text-muted-foreground">{t("backlog.ai.waitsForImport")}</span>}
          {request.data && <span role="status">{t("backlog.ai.queued", { count: Number(request.data.applications) })}</span>}
        </div>
        {request.isError && <Alert>{request.error.message}</Alert>}
      </CardContent>
    </Card>
  );
}
