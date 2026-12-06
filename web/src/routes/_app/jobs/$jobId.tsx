import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link } from "@tanstack/react-router";
import { ArrowLeft, Copy } from "lucide-react";
import { useEffect, useState } from "react";
import { useTranslation } from "react-i18next";
import { useMe } from "@/api/auth";
import { api, call, type Schemas } from "@/api/client";
import { jobAccessQuery, jobQuery, statusVariant, type JobDetail, type JobStatus } from "@/api/jobs";
import { ApplicantsBoard } from "@/components/applicants-board";
import { JobForm } from "@/components/job-form";
import { JobPublish } from "@/components/job-publish";
import { RubricEditor } from "@/components/rubric-editor";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { HelpButton } from "@/help/help-button";
import { Input } from "@/components/ui/input";
import { cn } from "@/lib/utils";

export const Route = createFileRoute("/_app/jobs/$jobId")({
  validateSearch: (raw: Record<string, unknown>): { tab?: "applicants" | "publish" } =>
    raw.tab === "applicants" || raw.tab === "publish" ? { tab: raw.tab } : {},
  component: JobPage,
});

function JobPage() {
  const { t } = useTranslation();
  const { jobId } = Route.useParams();
  const { tab } = Route.useSearch();
  const { data: me } = useMe();
  const queryClient = useQueryClient();
  const job = useQuery(jobQuery(jobId));
  const staff = me?.role === "Admin" || me?.role === "Recruiter";

  if (job.isPending) return <p className="text-sm text-muted-foreground">{t("common.loading")}</p>;
  if (job.isError || !job.data)
    return (
      <div className="flex flex-col gap-4">
        <Alert>{t("jobs.notFound")}</Alert>
        <BackLink />
      </div>
    );

  const j = job.data;
  const update = async (body: Schemas["JobRequest"]) => {
    const saved = await call(() => api.PUT("/api/jobs/{id}", { params: { path: { id: j.id } }, body }));
    queryClient.setQueryData(["jobs", "detail", j.id], saved);
    await queryClient.invalidateQueries({ queryKey: ["jobs", "list"] });
  };

  return (
    <div className="flex flex-col gap-6">
      <BackLink />
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="flex flex-col gap-1">
          <h1 className="text-2xl font-semibold">{j.title}</h1>
          <div className="flex flex-wrap items-center gap-2 text-sm">
            <span className="font-mono" data-testid="job-code">
              {j.code}
            </span>
            <HelpButton topic="job.status" label={t("jobs.columns.status")} />
            <Badge variant={statusVariant(j.status as JobStatus)} data-testid="job-status">
              {t(`jobs.status.${j.status}`)}
            </Badge>
          </div>
        </div>
        {staff && <StatusActions job={j} />}
      </div>
      <nav role="tablist" aria-label={t("jobs.tabs.label")} className="flex items-center gap-1 border-b border-border">
        {(staff ? (["details", "applicants", "publish"] as const) : (["details", "applicants"] as const)).map((x) => (
          <Link
            key={x}
            role="tab"
            aria-selected={(tab ?? "details") === x}
            to="/jobs/$jobId"
            params={{ jobId }}
            search={x === "details" ? {} : { tab: x }}
            replace
            className={cn("-mb-px border-b-2 border-transparent px-3 py-2 text-sm", (tab ?? "details") === x ? "border-primary font-medium" : "text-muted-foreground")}
          >
            {t(`jobs.tabs.${x}`)}
          </Link>
        ))}
        {/* One "?" for the whole tab bar: a "?" inside a tab would nest a button in a link. */}
        <HelpButton topic="job.tabs" label={t("jobs.tabs.label")} className="ms-1" />
      </nav>
      {tab === "applicants" ? (
        <ApplicantsBoard jobId={j.id} staff={staff} />
      ) : tab === "publish" && staff ? (
        <JobPublish jobId={j.id} />
      ) : (
        <>
      {!j.editable && <Alert variant="info">{t("jobs.readOnly")}</Alert>}
      <div className="grid gap-6 lg:grid-cols-[2fr_1fr]">
        <Card>
          <CardHeader>
            <CardTitle>{t("jobs.details")}</CardTitle>
          </CardHeader>
          <CardContent>
            <JobForm job={j} disabled={!staff || !j.editable} submitLabel={t("common.save")} onSubmit={update} />
          </CardContent>
        </Card>
        <div className="flex flex-col gap-6">
          <CodeCard job={j} />
          {staff && <SubjectTester />}
        </div>
      </div>
      <RubricEditor job={j} canEdit={staff} />
      {staff && <AccessCard jobId={j.id} />}
        </>
      )}
    </div>
  );
}

function BackLink() {
  const { t } = useTranslation();
  return (
    <Link to="/jobs" className="inline-flex items-center gap-1 text-sm text-muted-foreground hover:text-foreground">
      <ArrowLeft className="size-4" aria-hidden /> {t("jobs.back")}
    </Link>
  );
}

function StatusActions({ job }: { job: JobDetail }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [error, setError] = useState<string | null>(null);
  const move = useMutation({
    mutationFn: (status: JobStatus) => call(() => api.POST("/api/jobs/{id}/status", { params: { path: { id: job.id } }, body: { status } })),
    onMutate: () => setError(null),
    onSuccess: async (saved) => {
      queryClient.setQueryData(["jobs", "detail", job.id], saved);
      await queryClient.invalidateQueries({ queryKey: ["jobs", "list"] });
    },
    onError: (e) => setError(e.message),
  });
  const label = (to: JobStatus) =>
    to === "Open" && job.status === "Closed" ? t("jobs.move.reopen") : job.status === "Archived" ? t("jobs.move.restore") : t(`jobs.move.${to}`);

  return (
    <div className="flex flex-col items-end gap-2">
      <div className="flex flex-wrap gap-2">
        {(job.nextStatuses as JobStatus[]).map((to) => (
          <Button
            key={to}
            variant={to === "Archived" ? "outline" : "default"}
            disabled={move.isPending}
            onClick={() => {
              if (to === "Archived" && !window.confirm(t("jobs.confirmArchive"))) return;
              move.mutate(to);
            }}
          >
            {label(to)}
          </Button>
        ))}
      </div>
      {error && <Alert>{error}</Alert>}
    </div>
  );
}

function CodeCard({ job }: { job: JobDetail }) {
  const { t } = useTranslation();
  const [copied, setCopied] = useState(false);
  const copy = async () => {
    await navigator.clipboard.writeText(job.applySubject);
    setCopied(true);
    setTimeout(() => setCopied(false), 2000);
  };
  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
            {t("jobs.code.title")} <HelpButton topic="job.code" label={t("jobs.code.title")} />
          </CardTitle>
        <p className="text-sm text-muted-foreground">{t("jobs.code.hint")}</p>
      </CardHeader>
      <CardContent className="flex flex-col gap-2 text-sm">
        <p>{job.careersEmail ? t("jobs.code.applyText", { email: job.careersEmail }) : t("jobs.code.applyNoEmail")}</p>
        <div className="flex items-center gap-2">
          <code className="flex-1 rounded-md bg-muted px-3 py-2 font-mono text-xs break-all" data-testid="apply-subject">
            {job.applySubject}
          </code>
          <Button size="sm" variant="outline" onClick={copy} aria-label={t("common.copy")}>
            <Copy className="size-4" aria-hidden /> {copied ? t("common.copied") : t("common.copy")}
          </Button>
        </div>
        {!job.careersEmail && <p className="text-xs text-muted-foreground">{t("jobs.code.setEmail")}</p>}
      </CardContent>
    </Card>
  );
}

function SubjectTester() {
  const { t } = useTranslation();
  const [subject, setSubject] = useState("");
  const test = useMutation({ mutationFn: (s: string) => call(() => api.POST("/api/jobs/match-subject", { body: { subject: s } })) });
  return (
    <Card data-help-scope>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
            {t("jobs.tester.title")} <HelpButton topic="job.tester" label={t("jobs.tester.title")} />
          </CardTitle>
        <p className="text-sm text-muted-foreground">{t("jobs.tester.hint")}</p>
      </CardHeader>
      <CardContent>
        <form
          className="flex flex-col gap-2"
          onSubmit={(e) => {
            e.preventDefault();
            if (subject.trim()) test.mutate(subject);
          }}
        >
          <div className="flex gap-2">
            <Input aria-label={t("jobs.tester.subject")} placeholder={t("jobs.tester.subject")} maxLength={1000} value={subject} onChange={(e) => setSubject(e.target.value)} />
            <Button type="submit" variant="outline" disabled={test.isPending}>
              {t("jobs.tester.run")}
            </Button>
          </div>
          {test.isError && <Alert>{test.error.message}</Alert>}
          {test.data && (
            <ul className="flex flex-col gap-1 text-sm" data-testid="subject-matches">
              {test.data.length === 0 && <li className="text-muted-foreground">{t("jobs.tester.none")}</li>}
              {test.data.map((m) => (
                <li key={m.jobId}>
                  <Link to="/jobs/$jobId" params={{ jobId: m.jobId }} className="font-mono text-primary hover:underline">
                    {m.jobCode}
                  </Link>{" "}
                  {m.title} — <span className="text-muted-foreground">{t(`jobs.tester.match.${m.match}`)}</span>
                </li>
              ))}
            </ul>
          )}
        </form>
      </CardContent>
    </Card>
  );
}

function AccessCard({ jobId }: { jobId: string }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const access = useQuery(jobAccessQuery(jobId));
  const [selected, setSelected] = useState<string[]>([]);
  const [notice, setNotice] = useState<string | null>(null);
  useEffect(() => {
    if (access.data) setSelected(access.data.assigned);
  }, [access.data]);
  const save = useMutation({
    mutationFn: () => call(() => api.PUT("/api/jobs/{id}/access", { params: { path: { id: jobId } }, body: { userIds: selected } })),
    onMutate: () => setNotice(null),
    onSuccess: async () => {
      setNotice(t("jobs.access.saved"));
      await queryClient.invalidateQueries({ queryKey: ["jobs", "access", jobId] });
    },
  });
  const managers = access.data?.available ?? [];
  const ineligible = access.data?.ineligible ?? [];

  return (
    <Card data-help-scope>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
            {t("jobs.access.title")} <HelpButton topic="job.access" label={t("jobs.access.title")} />
          </CardTitle>
        <p className="text-sm text-muted-foreground">{t("jobs.access.hint")}</p>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {access.isError && <Alert>{access.error.message}</Alert>}
        {access.data && managers.length === 0 && ineligible.length === 0 && <p className="text-sm text-muted-foreground">{t("jobs.access.none")}</p>}
        {(managers.length > 0 || ineligible.length > 0) && (
          <>
            <ul className="flex flex-col gap-1">
              {[...managers.map((m) => ({ ...m, eligible: true })), ...ineligible.map((m) => ({ ...m, eligible: false }))].map((m) => (
                <li key={m.id}>
                  <label className="flex items-center gap-2 text-sm">
                    <input
                      type="checkbox"
                      checked={selected.includes(m.id)}
                      // Someone who is no longer an active Hiring manager can only be removed.
                      disabled={!m.eligible && !selected.includes(m.id)}
                      onChange={(e) => setSelected((s) => (e.target.checked ? [...s, m.id] : s.filter((x) => x !== m.id)))}
                    />
                    {m.displayName} <span className="text-muted-foreground">{m.email}</span>
                    {!m.eligible && <span className="text-xs font-medium text-danger">{t("jobs.access.ineligible")}</span>}
                  </label>
                </li>
              ))}
            </ul>
            {save.isError && <Alert>{save.error.message}</Alert>}
            {notice && <Alert variant="success">{notice}</Alert>}
            <div>
              <Button variant="outline" onClick={() => save.mutate()} disabled={save.isPending}>
                {t("jobs.access.save")}
              </Button>
            </div>
          </>
        )}
      </CardContent>
    </Card>
  );
}
