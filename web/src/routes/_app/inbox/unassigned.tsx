import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link, redirect, useNavigate } from "@tanstack/react-router";
import { Sparkles } from "lucide-react";
import { useEffect, useMemo, useState } from "react";
import { useTranslation } from "react-i18next";
import {
  acceptSuggestions,
  assignApplication,
  bulkAssign,
  INBOX_FILTERS,
  INBOX_PAGE,
  INBOX_SORTS,
  inboxDefaultSort,
  inboxQuery,
  type InboxFilter,
  type InboxRow,
  type InboxSort,
} from "@/api/candidates";
import { SortableTh } from "@/components/ui/sortable-th";
import { nextSort, type SortDir } from "@/lib/sort";
import { jobsQuery } from "@/api/jobs";
import { ShortDate } from "@/components/candidate-bits";
import { useMe } from "@/api/auth";
import { EraseCandidates } from "@/components/erase-candidate";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input, Select } from "@/components/ui/input";
import { HelpButton } from "@/help/help-button";
import { Table, Td, Th } from "@/components/ui/table";

type JobOption = { id: string; title: string; code: string };

/**
 * Doc 08 /inbox/unassigned: CVs whose email named no job. A Recruiter or Admin assigns them one by one or in bulk,
 * and accepts the backlog AI's suggestions (doc 03 §7). Historical mail is marked and can be filtered.
 */
const ISO_DAY = /^\d{4}-\d{2}-\d{2}$/;

export const Route = createFileRoute("/_app/inbox/unassigned")({
  validateSearch: (
    s: Record<string, unknown>,
  ): { filter?: InboxFilter; page?: number; sort?: InboxSort; dir?: SortDir; q?: string; source?: string; from?: string; to?: string; city?: string } => ({
    filter: INBOX_FILTERS.includes(s.filter as InboxFilter) && s.filter !== "All" ? (s.filter as InboxFilter) : undefined,
    page: typeof s.page === "number" && Number.isInteger(s.page) && s.page > 1 && s.page < 10_000 ? s.page : undefined,
    sort: INBOX_SORTS.includes(s.sort as InboxSort) ? (s.sort as InboxSort) : undefined,
    dir: s.dir === "asc" || s.dir === "desc" ? s.dir : undefined,
    q: typeof s.q === "string" && s.q.trim() && s.q.length <= 200 ? s.q : undefined,
    source: typeof s.source === "string" && /^[0-9a-f-]{36}$/i.test(s.source) ? s.source : undefined,
    from: typeof s.from === "string" && ISO_DAY.test(s.from) ? s.from : undefined,
    to: typeof s.to === "string" && ISO_DAY.test(s.to) ? s.to : undefined,
    city: typeof s.city === "string" && s.city.trim() && s.city.length <= 120 ? s.city : undefined,
  }),
  beforeLoad: ({ context }) => {
    if (context.me.role !== "Admin" && context.me.role !== "Recruiter") throw redirect({ to: "/" });
  },
  component: InboxPage,
});

function InboxPage() {
  const { t } = useTranslation();
  const { filter = "All", page = 1, sort: sortBy, dir, q, source, from, to, city } = Route.useSearch();
  const [text, setText] = useState(q ?? "");
  // Typing narrows the list after a short pause; the address keeps it, so paging and reloading keep it too.
  useEffect(() => {
    const id = window.setTimeout(() => {
      if ((q ?? "") !== text.trim()) void navigate({ search: (s) => ({ ...s, q: text.trim() || undefined, page: undefined }), replace: true });
    }, 350);
    return () => window.clearTimeout(id);
  }, [text]); // eslint-disable-line react-hooks/exhaustive-deps
  const narrowed = Boolean(q || source || from || to || city);
  const setNarrow = (patch: { source?: string; from?: string; to?: string; city?: string }) =>
    void navigate({ search: (s) => ({ ...s, ...patch, page: undefined }), replace: true });
  const navigate = useNavigate({ from: Route.fullPath });
  const queryClient = useQueryClient();
  // In the address, so paging and reloading keep it; a new tab starts from that tab's own order.
  const sort = sortBy ? { by: sortBy, dir: dir ?? "desc" } : inboxDefaultSort(filter);
  const onSort = (column: InboxSort) => {
    const next = nextSort(sort, column, (c) => (c === "Candidate" || c === "City" || c === "Subject" ? "asc" : "desc"));
    void navigate({ search: (s) => ({ ...s, sort: next.by, dir: next.dir, page: undefined }) });
  };
  const header = (column: InboxSort, label: string, hint?: string) => <SortableTh column={column} label={label} hint={hint} sort={sort} onSort={onSort} />;
  const inbox = useQuery(inboxQuery(filter, (page - 1) * INBOX_PAGE, sort, { q, source, from, to, city }));
  const jobsList = useQuery(jobsQuery(undefined, ""));
  // Open, closed and legacy jobs can take a CV; drafts and archived jobs cannot.
  const jobs = useMemo<JobOption[]>(() => (jobsList.data ?? []).filter((j) => j.status !== "Archived" && j.status !== "Draft"), [jobsList.data]);
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [bulkJob, setBulkJob] = useState("");
  const { data: me } = useMe();
  const [erasing, setErasing] = useState(false);
  const [erased, setErased] = useState<{ erased: number; blockedSenders: number } | null>(null);
  const rows = inbox.data?.rows ?? [];
  // One person can have several rows (applications): erase each person once.
  const selectedCandidates = [...new Set(rows.filter((r) => selected.has(r.applicationId)).map((r) => r.candidateId))];
  const total = Number(inbox.data?.total ?? 0);
  const pages = Math.max(1, Math.ceil(total / INBOX_PAGE));

  const refresh = async () => {
    setSelected(new Set());
    await queryClient.invalidateQueries({ queryKey: ["inbox"] });
    await queryClient.invalidateQueries({ queryKey: ["dashboard"] });
    await queryClient.invalidateQueries({ queryKey: ["backlog"] });
  };
  const assignMany = useMutation({ mutationFn: () => bulkAssign([...selected], bulkJob), onSuccess: refresh });
  const acceptMany = useMutation({ mutationFn: () => acceptSuggestions([...selected]), onSuccess: refresh });
  const result = assignMany.data ?? acceptMany.data;
  const selectedWithSuggestion = rows.filter((r) => selected.has(r.applicationId) && r.suggestedJobId).length;
  const allOnPage = rows.length > 0 && rows.every((r) => selected.has(r.applicationId));

  const toggle = (id: string) =>
    setSelected((s) => {
      const next = new Set(s);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });

  return (
    <div className="flex flex-col gap-4">
      <div>
        <h1 className="text-2xl font-semibold">{t("inbox.title")}</h1>
        <p className="mt-1 text-sm text-muted-foreground">{t("inbox.intro")}</p>
      </div>
      <nav className="flex flex-wrap items-center gap-1 border-b border-border" aria-label={t("inbox.filterLabel")}>
        {INBOX_FILTERS.map((f) => (
          <Link
            key={f}
            to="/inbox/unassigned"
            search={{ filter: f === "All" ? undefined : f }}
            onClick={() => setSelected(new Set())}
            className={`-mb-px border-b-2 px-3 py-2 text-sm ${filter === f ? "border-primary font-medium" : "border-transparent text-muted-foreground hover:text-foreground"}`}
            aria-current={filter === f ? "page" : undefined}
            data-testid={`inbox-filter-${f}`}
          >
            {t(`inbox.filters.${f}`)}
          </Link>
        ))}
        <HelpButton topic="inbox.filters" label={t("inbox.filterLabel")} className="ms-1" />
      </nav>
      <div className="flex flex-wrap items-end gap-2" data-testid="inbox-narrow">
        <label className="flex flex-col gap-1 text-xs text-muted-foreground">
          {t("inbox.search")}
          <Input
            type="search"
            className="h-8 w-64"
            value={text}
            maxLength={200}
            placeholder={t("inbox.searchPlaceholder")}
            onChange={(e) => setText(e.target.value)}
            data-testid="inbox-search"
          />
        </label>
        <label className="flex flex-col gap-1 text-xs text-muted-foreground">
          {t("inbox.mailbox")}
          <Select className="h-8 w-52" value={source ?? ""} onChange={(e) => setNarrow({ source: e.target.value || undefined })} data-testid="inbox-source">
            <option value="">{t("inbox.allMailboxes")}</option>
            {(inbox.data?.sources ?? []).map((m) => (
              <option key={m.id} value={m.id}>
                {m.name}
              </option>
            ))}
          </Select>
        </label>
        <label className="flex flex-col gap-1 text-xs text-muted-foreground">
          {t("inbox.city")}
          <Select className="h-8 w-44" value={city ?? ""} onChange={(e) => setNarrow({ city: e.target.value || undefined })} data-testid="inbox-city">
            <option value="">{t("inbox.allCities")}</option>
            {/* The chosen city stays selectable even when no unassigned candidate lives there any more. */}
            {city && !(inbox.data?.cities ?? []).some((c) => c.name.toLowerCase() === city.toLowerCase()) && <option value={city}>{city}</option>}
            {(inbox.data?.cities ?? []).map((c) => (
              <option key={c.name} value={c.name}>
                {c.name} ({c.count})
              </option>
            ))}
          </Select>
        </label>
        <label className="flex flex-col gap-1 text-xs text-muted-foreground">
          {t("inbox.from")}
          <Input type="date" className="h-8 w-40" value={from ?? ""} max={to} onChange={(e) => setNarrow({ from: e.target.value || undefined })} data-testid="inbox-from" />
        </label>
        <label className="flex flex-col gap-1 text-xs text-muted-foreground">
          {t("inbox.to")}
          <Input type="date" className="h-8 w-40" value={to ?? ""} min={from} onChange={(e) => setNarrow({ to: e.target.value || undefined })} data-testid="inbox-to" />
        </label>
        {narrowed && (
          <Button
            size="sm"
            variant="ghost"
            onClick={() => {
              setText("");
              void navigate({ search: (s) => ({ ...s, q: undefined, source: undefined, from: undefined, to: undefined, city: undefined, page: undefined }), replace: true });
            }}
          >
            {t("inbox.clearNarrow")}
          </Button>
        )}
        <HelpButton topic="inbox.search" label={t("inbox.search")} className="mb-1" />
      </div>
      {inbox.isError && <Alert>{t("common.error")}</Alert>}
      {inbox.data && rows.length === 0 && (
        <p className="rounded-md border border-dashed border-border p-6 text-center text-sm text-muted-foreground">{t("inbox.empty")}</p>
      )}
      {rows.length > 0 && (
        <>
          <div className="flex flex-wrap items-center gap-2 rounded-md border border-border bg-muted/40 p-2 text-sm" data-testid="inbox-bulk" data-help-scope>
            <HelpButton topic="inbox.bulk" label={t("inbox.bulkHelp")} />
            <span className="tabular-nums" aria-live="polite">
              {t("inbox.selected", { count: selected.size, total })}
            </span>
            <Select className="h-8 w-64" value={bulkJob} onChange={(e) => setBulkJob(e.target.value)} aria-label={t("inbox.bulkJob")}>
              <option value="">{t("candidates.pickJob")}</option>
              <JobOptions jobs={jobs} />
            </Select>
            <Button size="sm" disabled={selected.size === 0 || !bulkJob || assignMany.isPending} onClick={() => assignMany.mutate()}>
              {t("inbox.assignSelected")}
            </Button>
            <Button size="sm" variant="outline" disabled={selectedWithSuggestion === 0 || acceptMany.isPending} onClick={() => acceptMany.mutate()}>
              <Sparkles className="size-4" aria-hidden /> {t("inbox.acceptSelected", { count: selectedWithSuggestion })}
            </Button>
            {result && (
              <span role="status" className="text-muted-foreground">
                {t("inbox.bulkResult", { assigned: Number(result.assigned), skipped: Number(result.skipped) })}
              </span>
            )}
            {(assignMany.isError || acceptMany.isError) && <span role="alert" className="text-danger">{(assignMany.error ?? acceptMany.error)?.message}</span>}
            {me?.role === "Admin" && (
              <Button size="sm" variant="outline" className="ms-auto border-danger/40 text-danger" disabled={selectedCandidates.length === 0} onClick={() => setErasing(true)} data-testid="inbox-erase">
                {t("candidates.erase.eraseSelected")}
              </Button>
            )}
          </div>
          {erasing && selectedCandidates.length > 0 && (
            <EraseCandidates
              ids={selectedCandidates}
              onCancel={() => setErasing(false)}
              onDone={(r) => {
                setErasing(false);
                setErased(r);
                void refresh();
              }}
            />
          )}
          {erased && (
            <Alert variant="success">
              {t("candidates.erase.manyDone", { erased: erased.erased })} {erased.blockedSenders > 0 && t("candidates.erase.manyBlocked", { count: erased.blockedSenders })}
            </Alert>
          )}
          <div className="flex items-center gap-1 text-sm text-muted-foreground">
            <HelpButton topic="inbox.assign" label={t("inbox.assignHelp")} /> {t("inbox.assignHelp")}
          </div>
          <Table data-help-scope>
            <thead>
              <tr>
                <Th className="w-8">
                  <input
                    type="checkbox"
                    checked={allOnPage}
                    onChange={() => setSelected(allOnPage ? new Set() : new Set(rows.map((r) => r.applicationId)))}
                    aria-label={t("inbox.selectPage")}
                  />
                </Th>
                {header("Candidate", t("inbox.candidate"))}
                {header("City", t("inbox.city"))}
                {header("Subject", t("inbox.subject"))}
                {header("Received", t("inbox.received"))}
                {header("Confidence", t("inbox.assign"), t("inbox.suggestionConfidence"))}
              </tr>
            </thead>
            <tbody>
              {rows.map((row) => (
                <Row key={row.applicationId} row={row} jobs={jobs} checked={selected.has(row.applicationId)} onToggle={() => toggle(row.applicationId)} onDone={refresh} />
              ))}
            </tbody>
          </Table>
          {pages > 1 && (
            <div className="flex items-center justify-end gap-2 text-sm">
              <Button size="sm" variant="outline" disabled={page <= 1} onClick={() => void navigate({ search: (s) => ({ ...s, page: page - 1 > 1 ? page - 1 : undefined }) })}>
                {t("inbox.previous")}
              </Button>
              <span className="tabular-nums">{t("inbox.pageOf", { page, pages })}</span>
              <Button size="sm" variant="outline" disabled={page >= pages} onClick={() => void navigate({ search: (s) => ({ ...s, page: page + 1 }) })}>
                {t("inbox.next")}
              </Button>
            </div>
          )}
        </>
      )}
    </div>
  );
}

function JobOptions({ jobs }: { jobs: JobOption[] }) {
  return (
    <>
      {jobs.map((j) => (
        <option key={j.id} value={j.id}>
          {j.title} · {j.code}
        </option>
      ))}
    </>
  );
}

function Row({ row, jobs, checked, onToggle, onDone }: { row: InboxRow; jobs: JobOption[]; checked: boolean; onToggle: () => void; onDone: () => Promise<void> }) {
  const { t } = useTranslation();
  const [jobId, setJobId] = useState("");
  const assign = useMutation({ mutationFn: () => assignApplication(row.applicationId, jobId), onSuccess: onDone });
  const accept = useMutation({ mutationFn: () => acceptSuggestions([row.applicationId]), onSuccess: onDone });
  const name = row.candidateName ?? row.candidateCode;
  return (
    <tr data-testid="inbox-row">
      <Td>
        <input type="checkbox" checked={checked} onChange={onToggle} aria-label={t("inbox.select", { name })} />
      </Td>
      <Td>
        <Link to="/candidates/$candidateId" params={{ candidateId: row.candidateId }} className="font-medium hover:underline">
          {row.candidateName ?? t("candidates.unnamed")}
        </Link>{" "}
        <span className="font-mono text-xs text-muted-foreground">{row.candidateCode}</span>
        {row.headline && <div className="text-xs text-muted-foreground">{row.headline}</div>}
      </Td>
      <Td className="whitespace-nowrap" data-testid="inbox-city-cell">
        {row.city ?? <span className="text-muted-foreground">—</span>}
      </Td>
      <Td className="max-w-72" title={row.subject ?? ""}>
        <div className="truncate">{row.subject ?? "—"}</div>
        <div className="flex items-center gap-1 text-xs text-muted-foreground">
          {row.backlog && <Badge>{t("inbox.historical")}</Badge>}
          {row.sourceName}
        </div>
      </Td>
      <Td className="whitespace-nowrap">
        <ShortDate iso={row.receivedAt} />
      </Td>
      <Td>
        {row.suggestedJobId && (
          <div className="mb-1 flex flex-wrap items-center gap-2 text-xs" data-testid="inbox-suggestion">
            <Sparkles className="size-3.5 text-primary" aria-hidden />
            <span title={row.reason ?? undefined}>
              {t("inbox.suggests", { job: row.suggestedJobTitle ?? "—", confidence: Math.round(Number(row.confidence ?? 0) * 100) })}
            </span>
            <Button size="sm" variant="outline" className="h-6 px-2 text-xs" disabled={accept.isPending} onClick={() => accept.mutate()}>
              {t("inbox.accept")}
            </Button>
          </div>
        )}
        <form
          className="flex items-center gap-2"
          onSubmit={(e) => {
            e.preventDefault();
            if (jobId) assign.mutate();
          }}
        >
          <Select className="h-8 w-56" value={jobId} onChange={(e) => setJobId(e.target.value)} aria-label={t("inbox.pickJobFor", { name })}>
            <option value="">{t("candidates.pickJob")}</option>
            <JobOptions jobs={jobs} />
          </Select>
          <Button size="sm" type="submit" disabled={!jobId || assign.isPending}>
            {t("inbox.assign")}
          </Button>
        </form>
        {(assign.isError || accept.isError) && <span role="alert" className="text-xs text-danger">{(assign.error ?? accept.error)?.message}</span>}
      </Td>
    </tr>
  );
}
