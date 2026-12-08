import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link, useCanGoBack, useNavigate, useRouter } from "@tanstack/react-router";
import { ArrowLeft, Copy, RotateCcw, X } from "lucide-react";
import { cloneElement, lazy, Suspense, useId, useState } from "react";
import { useTranslation } from "react-i18next";
import { useMe } from "@/api/auth";
import { api, ApiError, call } from "@/api/client";
import {
  CANDIDATE_STATUSES,
  candidateActivityQuery,
  candidateApplicationsQuery,
  candidateEmailsQuery,
  candidateNotesQuery,
  candidateQuery,
  EDUCATION_LEVELS,
  setStage,
  STAGES,
  suggestStage,
  type CandidateApplication,
  type CandidateDetail,
  type Stage,
} from "@/api/candidates";
import { jobsQuery } from "@/api/jobs";
import { FitStars, ShortDate, StageBadge, StatusBadge } from "@/components/candidate-bits";
import { EraseCandidate } from "@/components/erase-candidate";
import { FitBreakdown } from "@/components/fit-breakdown";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input, Select, Textarea } from "@/components/ui/input";
import { Table, Td, Th } from "@/components/ui/table";
import { HelpButton } from "@/help/help-button";
import { cn } from "@/lib/utils";

const CvViewer = lazy(() => import("@/components/cv-viewer"));

const TABS = ["overview", "cv", "documents", "applications", "emails", "notes", "activity"] as const;
type Tab = (typeof TABS)[number];

export const Route = createFileRoute("/_app/candidates/$candidateId")({
  validateSearch: (raw: Record<string, unknown>): { tab?: Tab; doc?: string } => ({
    tab: TABS.includes(raw.tab as Tab) && raw.tab !== "overview" ? (raw.tab as Tab) : undefined,
    doc: typeof raw.doc === "string" && /^[0-9a-f-]{36}$/i.test(raw.doc) ? raw.doc : undefined,
  }),
  component: CandidatePage,
});

function CandidatePage() {
  const { t } = useTranslation();
  const { candidateId } = Route.useParams();
  const { tab = "overview", doc } = Route.useSearch();
  const { data: me } = useMe();
  const staff = me?.role === "Admin" || me?.role === "Recruiter";
  const candidate = useQuery(candidateQuery(candidateId));

  if (candidate.isPending) return <p className="text-sm text-muted-foreground">{t("common.loading")}</p>;
  if (candidate.isError || !candidate.data)
    return (
      <div className="flex flex-col gap-4">
        <BackLink />
        <Alert>{t("candidates.notFound")}</Alert>
      </div>
    );
  const c = candidate.data;
  const tabs = TABS.filter((x) => x !== "activity" || staff);
  const otherCount = c.documents.filter((d) => d.docType !== "Cv").length;

  return (
    <div className="flex flex-col gap-5">
      <BackLink />
      {c.mergedIntoId && (
        <Alert variant="info">
          {t("candidates.merged")}{" "}
          <Link to="/candidates/$candidateId" params={{ candidateId: c.mergedIntoId }} className="underline">
            {t("candidates.openMerged")}
          </Link>
        </Alert>
      )}
      <Header c={c} />
      <nav role="tablist" aria-label={t("candidates.tabs.label")} className="flex flex-wrap gap-1 border-b border-border">
        {tabs.map((x) => (
          <Link
            key={x}
            role="tab"
            aria-selected={tab === x}
            to="/candidates/$candidateId"
            params={{ candidateId }}
            search={{ tab: x === "overview" ? undefined : x }}
            replace
            className={cn("-mb-px border-b-2 border-transparent px-3 py-2 text-sm hover:text-foreground", tab === x ? "border-primary font-medium" : "text-muted-foreground")}
          >
            {t(`candidates.tabs.${x}`)}
            {x === "documents" && otherCount > 0 && <span className="ms-1 text-xs text-muted-foreground">({otherCount})</span>}
          </Link>
        ))}
        <HelpButton topic={`candidate.tab-${tab}`} label={t(`candidates.tabs.${tab}`)} className="ms-1 self-center" />
      </nav>
      <div role="tabpanel" data-help-scope>
        {tab === "overview" && <Overview c={c} />}
        {tab === "cv" && <CvTab c={c} doc={doc} />}
        {tab === "documents" && <OtherDocumentsTab c={c} doc={doc} />}
        {tab === "applications" && <ApplicationsTab c={c} staff={staff} />}
        {tab === "emails" && <EmailsTab id={c.id} />}
        {tab === "notes" && <NotesTab id={c.id} />}
        {tab === "activity" && staff && <ActivityTab id={c.id} />}
        {tab === "overview" && me?.role === "Admin" && !c.mergedIntoId && (
          <div className="mt-5 max-w-2xl">
            <EraseCandidate id={c.id} code={c.code} />
          </div>
        )}
      </div>
    </div>
  );
}

/**
 * Back to where the candidate was opened from (Unassigned, a job's board, search), like the browser's Back; opened
 * directly (a bookmark, a new tab), it goes to the candidates list.
 */
function BackLink() {
  const { t } = useTranslation();
  const router = useRouter();
  const canGoBack = useCanGoBack();
  return (
    <Link
      to="/candidates"
      onClick={(e) => {
        if (!canGoBack || e.metaKey || e.ctrlKey || e.shiftKey || e.button !== 0) return;
        e.preventDefault();
        router.history.back();
      }}
      className="inline-flex items-center gap-1 self-start text-sm text-muted-foreground hover:text-foreground"
      data-testid="candidate-back"
    >
      <ArrowLeft className="size-4" aria-hidden /> {t("candidates.back")}
    </Link>
  );
}

// ---- header -------------------------------------------------------------------------------------------

function Header({ c }: { c: CandidateDetail }) {
  const { t } = useTranslation();
  const [copied, setCopied] = useState<string | null>(null);
  const copy = async (value: string) => {
    await navigator.clipboard?.writeText(value);
    setCopied(value);
    setTimeout(() => setCopied(null), 1500);
  };
  return (
    <div className="flex flex-col gap-2">
      <div className="flex flex-wrap items-center gap-3">
        <h1 className="text-2xl font-semibold" data-testid="candidate-name">
          {c.fullName ?? t("candidates.unnamed")}
        </h1>
        <span className="font-mono text-sm text-muted-foreground" data-testid="candidate-code">
          {c.code}
        </span>
        <StatusBadge status={c.status} />
        <HelpButton topic="candidate.header" label={t("candidates.headerHelp")} />
        {c.tags.map((tag) => (
          <Badge key={tag}>{tag}</Badge>
        ))}
      </div>
      {c.headline && <p className="text-muted-foreground">{c.headline}</p>}
      <div className="flex flex-wrap items-center gap-x-5 gap-y-1 text-sm">
        {c.contacts.map((x) => (
          <button key={x.kind + x.value} type="button" onClick={() => void copy(x.value)} className="inline-flex items-center gap-1 hover:underline" title={t("candidates.copy")}>
            <Copy className="size-3.5" aria-hidden />
            <span>{x.value}</span>
            <span className="sr-only">{t("candidates.copy")}</span>
            {copied === x.value && <span className="text-xs text-success">{t("common.copied")}</span>}
          </button>
        ))}
        <span className="text-muted-foreground">{t("candidates.timesReceived", { count: Number(c.timesReceived) })}</span>
        <span className="text-muted-foreground">
          {t("candidates.firstSeen")} <ShortDate iso={c.firstSeenAt} /> · {t("candidates.lastSeen")} <ShortDate iso={c.lastSeenAt} />
        </span>
      </div>
    </div>
  );
}

// ---- overview -----------------------------------------------------------------------------------------

function Overview({ c }: { c: CandidateDetail }) {
  const { t } = useTranslation();
  const [editing, setEditing] = useState(false);
  const manual = new Set(c.manualFields);
  return (
    <div className="grid gap-5 lg:grid-cols-[2fr_1fr]">
      <div className="flex flex-col gap-5">
        <Card>
          <CardHeader className="flex-row items-center justify-between">
            <CardTitle className="flex items-center gap-1">
              {t("candidates.profile")} <HelpButton topic="candidate.profile" label={t("candidates.profile")} />
            </CardTitle>
            {c.canEdit && !editing && (
              <Button size="sm" variant="outline" onClick={() => setEditing(true)}>
                {t("common.edit")}
              </Button>
            )}
          </CardHeader>
          <CardContent>
            {editing ? (
              <EditProfile c={c} onDone={() => setEditing(false)} />
            ) : (
              <dl className="grid grid-cols-[10rem_1fr] gap-x-4 gap-y-2 text-sm">
                <Field c={c} field="full_name" label={t("candidates.fields.fullName")} value={c.fullName} manual={manual} />
                <Field c={c} field="headline" label={t("candidates.fields.headline")} value={c.headline} manual={manual} />
                <Field c={c} field="location" label={t("candidates.fields.location")} value={[c.locationCity, c.locationCountry].filter(Boolean).join(", ")} manual={manual} />
                <Field c={c} field="years_experience" label={t("candidates.fields.years")} value={c.yearsExperience === null || c.yearsExperience === undefined ? null : String(c.yearsExperience)} manual={manual} />
                <Field c={c} field="education_level" label={t("candidates.fields.education")} value={c.educationLevel ? t(`education.${c.educationLevel}`, { defaultValue: c.educationLevel }) : null} manual={manual} />
                <dt className="text-muted-foreground">{t("candidates.fields.status")}</dt>
                <dd>{t(`candidates.status.${c.status}`)}</dd>
                {c.generalQualityScore !== null && c.generalQualityScore !== undefined && (
                  <>
                    <dt className="text-muted-foreground">{t("candidates.fields.quality")}</dt>
                    <dd>{String(c.generalQualityScore)} / 100</dd>
                  </>
                )}
              </dl>
            )}
          </CardContent>
        </Card>
        <Card>
          <CardHeader>
            <CardTitle className="flex items-center gap-1">
              {t("candidates.experience")} <HelpButton topic="candidate.experience" label={t("candidates.experience")} />
            </CardTitle>
          </CardHeader>
          <CardContent>
            {c.experience.length === 0 ? (
              <p className="text-sm text-muted-foreground">{t("common.none")}</p>
            ) : (
              <ol className="flex flex-col gap-3 text-sm">
                {c.experience.map((e, i) => (
                  <li key={i}>
                    <div className="font-medium">
                      {e.title}
                      {e.company && <span className="font-normal text-muted-foreground"> · {e.company}</span>}
                    </div>
                    <div className="text-xs text-muted-foreground">
                      {[e.start, e.isCurrent ? t("candidates.present") : e.end].filter(Boolean).join(" – ")}
                      {e.industry && ` · ${e.industry}`}
                    </div>
                    {e.summary && <p className="mt-1">{e.summary}</p>}
                  </li>
                ))}
              </ol>
            )}
          </CardContent>
        </Card>
        <Card>
          <CardHeader>
            <CardTitle className="flex items-center gap-1">
              {t("candidates.education")} <HelpButton topic="candidate.education" label={t("candidates.education")} />
            </CardTitle>
          </CardHeader>
          <CardContent>
            {c.education.length === 0 ? (
              <p className="text-sm text-muted-foreground">{t("common.none")}</p>
            ) : (
              <ul className="flex flex-col gap-2 text-sm">
                {c.education.map((e, i) => (
                  <li key={i}>
                    <span className="font-medium">{e.degree ?? t(`education.${e.level}`, { defaultValue: e.level })}</span>
                    {e.field && ` · ${e.field}`}
                    <span className="text-muted-foreground">
                      {e.institution && ` · ${e.institution}`}
                      {e.graduationYear && ` (${e.graduationYear})`}
                    </span>
                  </li>
                ))}
              </ul>
            )}
          </CardContent>
        </Card>
      </div>
      <div className="flex flex-col gap-5">
        <Skills c={c} />
        <Card>
          <CardHeader>
            <CardTitle className="flex items-center gap-1">
              {t("candidates.languages")} <HelpButton topic="candidate.languages" label={t("candidates.languages")} />
            </CardTitle>
          </CardHeader>
          <CardContent className="flex flex-wrap gap-1.5">
            {c.languages.length === 0 && <span className="text-sm text-muted-foreground">{t("common.none")}</span>}
            {c.languages.map((l) => (
              <Badge key={l.language}>
                {l.language} · {l.proficiency}
              </Badge>
            ))}
          </CardContent>
        </Card>
        {c.certifications.length > 0 && (
          <Card>
            <CardHeader>
              <CardTitle className="flex items-center gap-1">
              {t("candidates.certifications")} <HelpButton topic="candidate.certifications" label={t("candidates.certifications")} />
            </CardTitle>
            </CardHeader>
            <CardContent>
              <ul className="text-sm">
                {c.certifications.map((x, i) => (
                  <li key={i}>
                    {x.name}
                    <span className="text-muted-foreground">{[x.issuer, x.year].filter(Boolean).map((v) => ` · ${v}`)}</span>
                  </li>
                ))}
              </ul>
            </CardContent>
          </Card>
        )}
      </div>
    </div>
  );
}

function useCandidateMutation<T>(id: string, fn: (arg: T) => Promise<unknown>) {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: fn,
    onSuccess: async (data) => {
      if (data && typeof data === "object" && "code" in data && "manualFields" in data) queryClient.setQueryData(["candidates", id, "detail"], data);
      await queryClient.invalidateQueries({ queryKey: ["candidates", id] });
      await queryClient.invalidateQueries({ queryKey: ["search"] });
    },
  });
}

function Field({ c, field, label, value, manual }: { c: CandidateDetail; field: string; label: string; value?: string | null; manual: Set<string> }) {
  const { t } = useTranslation();
  const reset = useCandidateMutation(c.id, () => call(() => api.POST("/api/candidates/{id}/fields/{field}/reset", { params: { path: { id: c.id, field } } })));
  return (
    <>
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="flex flex-wrap items-center gap-2">
        <span>{value || "—"}</span>
        {manual.has(field) && (
          <>
            <Badge title={t("candidates.manualHint")}>{t("candidates.manual")}</Badge>
            {c.canEdit && (
              <Button size="sm" variant="ghost" className="h-6 px-1.5 text-xs" onClick={() => reset.mutate(undefined)} disabled={reset.isPending}>
                <RotateCcw className="size-3" aria-hidden /> {t("candidates.useAi")}
              </Button>
            )}
          </>
        )}
      </dd>
    </>
  );
}

function EditProfile({ c, onDone }: { c: CandidateDetail; onDone: () => void }) {
  const { t } = useTranslation();
  const [form, setForm] = useState({
    fullName: c.fullName ?? "",
    headline: c.headline ?? "",
    locationCity: c.locationCity ?? "",
    locationCountry: c.locationCountry ?? "",
    yearsExperience: c.yearsExperience === null || c.yearsExperience === undefined ? "" : String(c.yearsExperience),
    educationLevel: c.educationLevel ?? "",
    status: c.status,
    tags: c.tags.join(", "),
  });
  const save = useCandidateMutation(c.id, () =>
    call(() =>
      api.PUT("/api/candidates/{id}", {
        params: { path: { id: c.id } },
        body: {
          fullName: form.fullName || null,
          headline: form.headline || null,
          locationCity: form.locationCity || null,
          locationCountry: form.locationCountry || null,
          yearsExperience: form.yearsExperience === "" ? null : Number(form.yearsExperience),
          educationLevel: form.educationLevel || null,
          status: form.status,
          tags: form.tags.split(",").map((x) => x.trim()).filter(Boolean),
        },
      }),
    ),
  );
  const set = (key: keyof typeof form) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) => setForm({ ...form, [key]: e.target.value });
  const errors = save.error instanceof ApiError ? save.error.fieldErrors : {};
  return (
    <form
      className="grid gap-3 sm:grid-cols-2"
      onSubmit={(e) => {
        e.preventDefault();
        save.mutate(undefined, { onSuccess: onDone });
      }}
    >
      <Labelled help="candidate.fullName" label={t("candidates.fields.fullName")}>
        <Input value={form.fullName} onChange={set("fullName")} maxLength={200} />
      </Labelled>
      <Labelled help="candidate.headline" label={t("candidates.fields.headline")}>
        <Input value={form.headline} onChange={set("headline")} maxLength={300} />
      </Labelled>
      <Labelled help="candidate.city" label={t("candidates.fields.city")}>
        <Input value={form.locationCity} onChange={set("locationCity")} maxLength={120} />
      </Labelled>
      <Labelled help="candidate.country" label={t("candidates.fields.country")}>
        <Input value={form.locationCountry} onChange={set("locationCountry")} maxLength={120} />
      </Labelled>
      <Labelled help="candidate.years" label={t("candidates.fields.years")}>
        <Input type="number" min={0} max={80} step={0.1} value={form.yearsExperience} onChange={set("yearsExperience")} aria-invalid={!!errors.yearsExperience} />
      </Labelled>
      <Labelled help="candidate.educationLevel" label={t("candidates.fields.education")}>
        <Select value={form.educationLevel} onChange={set("educationLevel")}>
          <option value="">{t("common.none")}</option>
          {EDUCATION_LEVELS.map((l) => (
            <option key={l} value={l}>
              {t(`education.${l}`)}
            </option>
          ))}
        </Select>
      </Labelled>
      <Labelled help="candidate.status" label={t("candidates.fields.status")}>
        <Select value={form.status} onChange={set("status")}>
          {CANDIDATE_STATUSES.map((s) => (
            <option key={s} value={s}>
              {t(`candidates.status.${s}`)}
            </option>
          ))}
        </Select>
      </Labelled>
      <Labelled help="candidate.tags" label={t("candidates.fields.tags")}>
        <Input value={form.tags} onChange={set("tags")} placeholder={t("candidates.tagsHint")} />
      </Labelled>
      <p className="text-xs text-muted-foreground sm:col-span-2">{t("candidates.editHint")}</p>
      {save.isError && <Alert className="sm:col-span-2">{save.error.message}</Alert>}
      <div className="flex gap-2 sm:col-span-2">
        <Button type="submit" disabled={save.isPending}>
          {save.isPending ? t("common.saving") : t("common.save")}
        </Button>
        <Button type="button" variant="ghost" onClick={onDone}>
          {t("common.cancel")}
        </Button>
      </div>
    </form>
  );
}

function Labelled({ label, help, children }: { label: string; help: string; children: React.ReactElement<{ id?: string }> }) {
  // htmlFor, not nesting: a label names its first labelable child, which would be the help button.
  const id = useId();
  return (
    <div className="flex flex-col gap-1 text-sm">
      <span className="flex items-center gap-1 font-medium">
        <label htmlFor={id}>{label}</label> <HelpButton topic={help} label={label} />
      </span>
      {cloneElement(children, { id })}
    </div>
  );
}

function Skills({ c }: { c: CandidateDetail }) {
  const { t } = useTranslation();
  const [name, setName] = useState("");
  const add = useCandidateMutation(c.id, (skill: string) => call(() => api.POST("/api/candidates/{id}/skills", { params: { path: { id: c.id } }, body: { name: skill } })));
  const remove = useCandidateMutation(c.id, (skillId: string) =>
    call(() => api.DELETE("/api/candidates/{id}/skills/{skillId}", { params: { path: { id: c.id, skillId } } })),
  );
  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
              {t("candidates.skills")} <HelpButton topic="candidate.skills" label={t("candidates.skills")} />
            </CardTitle>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <div className="flex flex-wrap gap-1.5" data-testid="candidate-skills">
          {c.skills.length === 0 && <span className="text-sm text-muted-foreground">{t("common.none")}</span>}
          {c.skills.map((s) => (
            <Badge key={s.skillId} variant={s.source === "Manual" ? "healthy" : "neutral"} title={s.source === "Manual" ? t("candidates.manualSkill") : t("candidates.aiSkill")}>
              {s.name}
              {s.years !== null && s.years !== undefined && ` · ${String(s.years)}y`}
              {c.canEdit && s.source === "Manual" && (
                <button type="button" className="ms-1" onClick={() => remove.mutate(s.skillId)} aria-label={t("candidates.removeSkill", { name: s.name })}>
                  <X className="size-3" aria-hidden />
                </button>
              )}
            </Badge>
          ))}
        </div>
        {c.canEdit && (
          <form
            className="flex gap-2"
            onSubmit={(e) => {
              e.preventDefault();
              if (name.trim()) add.mutate(name.trim(), { onSuccess: () => setName("") });
            }}
          >
            <Input className="h-8" value={name} onChange={(e) => setName(e.target.value)} maxLength={100} placeholder={t("candidates.addSkill")} aria-label={t("candidates.addSkill")} />
            <Button size="sm" type="submit" disabled={add.isPending || !name.trim()}>
              {t("candidates.add")}
            </Button>
          </form>
        )}
      </CardContent>
    </Card>
  );
}

// ---- CV -----------------------------------------------------------------------------------------------

function CvTab({ c, doc }: { c: CandidateDetail; doc?: string }) {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const cvs = c.documents.filter((d) => d.docType === "Cv");
  const primary = cvs.find((d) => d.isPrimary) ?? cvs[0];
  const current = cvs.find((d) => d.id === doc) ?? primary;
  if (!current) return <p className="text-sm text-muted-foreground">{t("cv.none")}</p>;
  return (
    <div className="flex flex-col gap-3">
      {cvs.length > 1 && (
        <label className="flex items-center gap-2 self-start text-sm">
          <span>{t("cv.version")}</span>
          <Select
            className="h-8 w-auto"
            value={current.id}
            onChange={(e) => void navigate({ to: "/candidates/$candidateId", params: { candidateId: c.id }, search: { tab: "cv", doc: e.target.value }, replace: true })}
          >
            {cvs.map((d) => (
              <option key={d.id} value={d.id}>
                {new Date(d.createdAt).toLocaleDateString()} · {d.kind.toUpperCase()}
                {d.isPrimary ? ` · ${t("cv.primary")}` : ""}
              </option>
            ))}
          </Select>
        </label>
      )}
      {current.file === "Purged" ? (
        <Alert variant="info">{t("cv.purged")}</Alert>
      ) : (
        <Suspense fallback={<p className="text-sm text-muted-foreground">{t("cv.loading")}</p>}>
          <CvViewer candidateId={c.id} documentId={current.id} />
        </Suspense>
      )}
      {current.ocrUsed && <p className="text-xs text-muted-foreground">{t("cv.ocr")}</p>}
    </div>
  );
}

/** Certificates, letters, IDs and other files that came with the person's CV (ADR 0027). */
function OtherDocumentsTab({ c, doc }: { c: CandidateDetail; doc?: string }) {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const others = c.documents.filter((d) => d.docType !== "Cv");
  const current = others.find((d) => d.id === doc) ?? others[0];
  if (!current) return <p className="text-sm text-muted-foreground" data-testid="other-docs-none">{t("cv.otherNone")}</p>;
  return (
    <div className="flex flex-col gap-3">
      <ul className="flex flex-wrap gap-2" data-testid="other-docs">
        {others.map((d) => (
          <li key={d.id}>
            <Button
              size="sm"
              variant={d.id === current.id ? "default" : "outline"}
              onClick={() => void navigate({ to: "/candidates/$candidateId", params: { candidateId: c.id }, search: { tab: "documents", doc: d.id }, replace: true })}
            >
              {d.fileName ?? d.kind.toUpperCase()} · {t(`cv.docType.${d.docType}`)}
            </Button>
          </li>
        ))}
      </ul>
      <p className="text-xs text-muted-foreground">
        {t(`cv.docType.${current.docType}`)} · {new Date(current.createdAt).toLocaleDateString()} · {t("cv.pages", { count: current.pageCount })}
      </p>
      {current.file === "Purged" ? (
        <Alert variant="info">{t("cv.purged")}</Alert>
      ) : (
        <Suspense fallback={<p className="text-sm text-muted-foreground">{t("cv.loading")}</p>}>
          <CvViewer candidateId={c.id} documentId={current.id} />
        </Suspense>
      )}
    </div>
  );
}

// ---- applications -------------------------------------------------------------------------------------

function ApplicationsTab({ c, staff }: { c: CandidateDetail; staff: boolean }) {
  const { t } = useTranslation();
  const apps = useQuery(candidateApplicationsQuery(c.id));
  if (apps.isPending) return <p className="text-sm text-muted-foreground">{t("common.loading")}</p>;
  if (apps.isError) return <Alert>{t("common.error")}</Alert>;
  return (
    <div className="flex flex-col gap-4">
      {staff && c.canEdit && <AddToJob c={c} applied={apps.data.map((a) => a.jobId).filter((x): x is string => !!x)} />}
      {apps.data.length === 0 && <p className="text-sm text-muted-foreground">{t("candidates.noApplications")}</p>}
      {apps.data.map((a) => (
        <ApplicationCard key={a.id} a={a} staff={staff} />
      ))}
    </div>
  );
}

function ApplicationCard({ a, staff }: { a: CandidateApplication; staff: boolean }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const change = useMutation({
    mutationFn: (stage: Stage) => (staff ? setStage(a.id, stage) : suggestStage(a.id, stage)),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ["candidates", a.candidateId] });
      await queryClient.invalidateQueries({ queryKey: ["jobs", "applicants"] });
      await queryClient.invalidateQueries({ queryKey: ["dashboard"] });
    },
  });
  return (
    <Card data-testid="application">
      <CardContent className="flex flex-col gap-3 p-4">
        <div className="flex flex-wrap items-center gap-3">
          {a.jobId ? (
            <Link to="/jobs/$jobId" params={{ jobId: a.jobId }} className="font-medium hover:underline">
              {a.jobTitle} <span className="font-mono text-xs text-muted-foreground">{a.jobCode}</span>
            </Link>
          ) : (
            <span className="font-medium">{t("candidates.unassigned")}</span>
          )}
          <StageBadge stage={a.stage} />
          <HelpButton topic="candidate.application" label={t("candidates.applicationHelp")} />
          <Badge variant={a.attribution === "Exact" || a.attribution === "Manual" ? "healthy" : a.attribution === "Unassigned" ? "neutral" : "degraded"} title={t("candidates.attributionHint")}>
            {t(`attribution.${a.attribution}`, { defaultValue: a.attribution })}
          </Badge>
          {a.jobId && <FitStars score={a.fitScore} rating={a.fitRating} />}
          {a.knockoutFailed && <Badge variant="unhealthy">{t("fit.knockout")}</Badge>}
        </div>
        <p className="text-xs text-muted-foreground">
          <ShortDate iso={a.receivedAt} /> · {a.sourceName}
          {Number(a.messages) > 1 && ` · ${t("candidates.emailsCount", { count: Number(a.messages) })}`}
        </p>
        {a.suggestedStage && (
          <div className="flex flex-wrap items-center gap-2 text-sm" data-testid="suggestion">
            <Badge variant="degraded">{t("candidates.suggested", { stage: t(`stage.${a.suggestedStage}`), by: a.suggestedBy ?? "" })}</Badge>
            {staff && (
              <Button size="sm" variant="outline" className="h-7" onClick={() => change.mutate(a.suggestedStage as Stage)} disabled={change.isPending}>
                {t("candidates.accept")}
              </Button>
            )}
          </div>
        )}
        {a.jobId && (
          // A div, not a label: a label names its first labelable child, which would be the help button.
          <div className="flex items-center gap-2 self-start text-sm">
            <span className="flex items-center gap-1">
              {staff ? t("candidates.changeStage") : t("candidates.suggestStage")}{" "}
              <HelpButton topic="candidate.stage" label={staff ? t("candidates.changeStage") : t("candidates.suggestStage")} />
            </span>
            <Select
              className="h-8 w-auto"
              aria-label={staff ? t("candidates.changeStage") : t("candidates.suggestStage")}
              value={staff ? a.stage : (a.suggestedStage ?? a.stage)}
              onChange={(e) => change.mutate(e.target.value as Stage)}
              disabled={change.isPending}
            >
              {STAGES.map((s) => (
                <option key={s} value={s}>
                  {t(`stage.${s}`)}
                </option>
              ))}
            </Select>
          </div>
        )}
        {change.isError && <Alert>{change.error.message}</Alert>}
        {a.jobId && (
          <details>
            <summary className="cursor-pointer text-sm text-primary">{t("fit.show")}</summary>
            <div className="mt-3">
              <FitBreakdown jobId={a.jobId} applicationId={a.id} canOverride={staff} />
            </div>
          </details>
        )}
      </CardContent>
    </Card>
  );
}

function AddToJob({ c, applied }: { c: CandidateDetail; applied: string[] }) {
  const { t } = useTranslation();
  const jobs = useQuery(jobsQuery("Open", ""));
  const [jobId, setJobId] = useState("");
  const add = useCandidateMutation(c.id, (job: string) => call(() => api.POST("/api/candidates/{id}/applications", { params: { path: { id: c.id } }, body: { jobId: job } })));
  const options = (jobs.data ?? []).filter((j) => !applied.includes(j.id));
  if (options.length === 0) return null;
  return (
    <form
      className="flex flex-wrap items-center gap-2"
      onSubmit={(e) => {
        e.preventDefault();
        if (jobId) add.mutate(jobId, { onSuccess: () => setJobId("") });
      }}
    >
      <Select className="h-9 w-auto" value={jobId} onChange={(e) => setJobId(e.target.value)} aria-label={t("candidates.addToJob")}>
        <option value="">{t("candidates.pickJob")}</option>
        {options.map((j) => (
          <option key={j.id} value={j.id}>
            {j.title} · {j.code}
          </option>
        ))}
      </Select>
      <Button type="submit" variant="outline" disabled={!jobId || add.isPending}>
        {t("candidates.addToJob")}
      </Button>
      {add.isError && <span role="alert" className="text-sm text-danger">{add.error.message}</span>}
    </form>
  );
}

// ---- emails, notes, activity --------------------------------------------------------------------------

function EmailsTab({ id }: { id: string }) {
  const { t } = useTranslation();
  const emails = useQuery(candidateEmailsQuery(id));
  if (emails.isPending) return <p className="text-sm text-muted-foreground">{t("common.loading")}</p>;
  if (emails.isError) return <Alert>{t("common.error")}</Alert>;
  return (
    <Table>
      <thead>
        <tr>
          <Th>{t("candidates.emails.date")}</Th>
          <Th>{t("candidates.emails.mailbox")}</Th>
          <Th>{t("candidates.emails.subject")}</Th>
          <Th>{t("candidates.emails.job")}</Th>
        </tr>
      </thead>
      <tbody>
        {emails.data.map((e) => (
          <tr key={e.messageId}>
            <Td>
              <ShortDate iso={e.receivedAt} />
            </Td>
            <Td>{e.sourceName}</Td>
            <Td>
              {e.subject ?? "—"}
              {!e.fromCandidate && (
                <Badge variant="degraded" className="ms-2" title={t("candidates.emails.thirdPartyHint")}>
                  {t("candidates.emails.thirdParty")}
                </Badge>
              )}
            </Td>
            <Td className="font-mono text-xs">{e.jobCode ?? "—"}</Td>
          </tr>
        ))}
      </tbody>
    </Table>
  );
}

function NotesTab({ id }: { id: string }) {
  const { t } = useTranslation();
  const { data: me } = useMe();
  const notes = useQuery(candidateNotesQuery(id));
  const [body, setBody] = useState("");
  const add = useCandidateMutation(id, (text: string) => call(() => api.POST("/api/candidates/{id}/notes", { params: { path: { id } }, body: { body: text } })));
  const remove = useCandidateMutation(id, (noteId: string) => call(() => api.DELETE("/api/candidates/{id}/notes/{noteId}", { params: { path: { id, noteId } } })));
  return (
    <div className="flex max-w-3xl flex-col gap-4">
      <form
        className="flex flex-col gap-2"
        onSubmit={(e) => {
          e.preventDefault();
          if (body.trim()) add.mutate(body, { onSuccess: () => setBody("") });
        }}
      >
        <Textarea value={body} onChange={(e) => setBody(e.target.value)} maxLength={4000} placeholder={t("candidates.notes.placeholder")} aria-label={t("candidates.notes.add")} />
        <Button type="submit" className="self-start" disabled={add.isPending || !body.trim()}>
          {t("candidates.notes.add")}
        </Button>
        {add.isError && <Alert>{add.error.message}</Alert>}
      </form>
      {me?.role === "HiringManager" && <p className="text-xs text-muted-foreground">{t("candidates.notes.ownOnly")}</p>}
      {notes.data?.length === 0 && <p className="text-sm text-muted-foreground">{t("candidates.notes.none")}</p>}
      <ul className="flex flex-col gap-3">
        {notes.data?.map((n) => (
          <li key={n.id} className="rounded-md border border-border p-3" data-testid="note">
            <div className="mb-1 flex items-center gap-2 text-xs text-muted-foreground">
              <span className="font-medium text-foreground">{n.authorName}</span>
              <span>{new Date(n.createdAt).toLocaleString()}</span>
              {n.canDelete && (
                <Button size="sm" variant="ghost" className="ms-auto h-6 px-1.5" onClick={() => remove.mutate(n.id)} aria-label={t("candidates.notes.delete")}>
                  <X className="size-3" aria-hidden />
                </Button>
              )}
            </div>
            <p className="whitespace-pre-wrap text-sm">{n.body}</p>
          </li>
        ))}
      </ul>
    </div>
  );
}

function ActivityTab({ id }: { id: string }) {
  const { t } = useTranslation();
  const activity = useQuery(candidateActivityQuery(id));
  if (activity.isPending) return <p className="text-sm text-muted-foreground">{t("common.loading")}</p>;
  if (activity.isError) return <Alert>{t("common.error")}</Alert>;
  if (activity.data.length === 0) return <p className="text-sm text-muted-foreground">{t("candidates.activity.none")}</p>;
  return (
    <Table>
      <thead>
        <tr>
          <Th>{t("candidates.activity.when")}</Th>
          <Th>{t("candidates.activity.who")}</Th>
          <Th>{t("candidates.activity.what")}</Th>
        </tr>
      </thead>
      <tbody>
        {activity.data.map((a, i) => (
          <tr key={i}>
            <Td className="whitespace-nowrap">{new Date(a.at).toLocaleString()}</Td>
            <Td>{a.userName ?? t("candidates.activity.system")}</Td>
            <Td>{t(`audit.${a.action}`, { defaultValue: a.action })}</Td>
          </tr>
        ))}
      </tbody>
    </Table>
  );
}
