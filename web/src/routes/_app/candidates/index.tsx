import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link, useNavigate } from "@tanstack/react-router";
import { useWindowVirtualizer } from "@tanstack/react-virtual";
import { ArrowDown, ArrowUp, Bookmark, ChevronLeft, ChevronRight, Download, Search, X } from "lucide-react";
import { useEffect, useId, useMemo, useRef, useState } from "react";
import { useTranslation } from "react-i18next";
import { useMe } from "@/api/auth";
import { api, ApiError, call, type Schemas } from "@/api/client";
import {
  candidateSearchQuery,
  EDUCATION_LEVELS,
  savedSearchesQuery,
  textSearchQuery,
  type SearchHit,
} from "@/api/candidates";
import { exportCandidates, RECRUITER_EXPORT_MAX, saveBlob } from "@/api/candidates";
import { jobsQuery } from "@/api/jobs";
import { FitStars, Highlighted, ShortDate, StatusBadge } from "@/components/candidate-bits";
import { EraseCandidates } from "@/components/erase-candidate";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import { Input, Select } from "@/components/ui/input";
import { HelpButton } from "@/help/help-button";
import {
  clean,
  FACET_KEYS,
  fromSearchRequest,
  hasFilters,
  PAGE_SIZE,
  parseSearchParams,
  SORT_FIELDS,
  splitSort,
  toggleValue,
  toSearchRequest,
  type FacetKey,
  type SearchParams,
} from "@/lib/search-params";
import { cn } from "@/lib/utils";

export const Route = createFileRoute("/_app/candidates/")({
  validateSearch: (raw: Record<string, unknown>): SearchParams => parseSearchParams(raw),
  component: SearchPage,
});

const DEBOUNCE_MS = 120;

function SearchPage() {
  const { t } = useTranslation();
  const params = Route.useSearch();
  const navigate = useNavigate({ from: Route.fullPath });
  const { data: me } = useMe();
  const staff = me?.role === "Admin" || me?.role === "Recruiter";
  const inputRef = useRef<HTMLInputElement>(null);
  const [text, setText] = useState(params.q ?? "");

  // The box is typed into; the URL follows after a short pause (no history entry per keystroke).
  useEffect(() => setText(params.q ?? ""), [params.q]);
  useEffect(() => {
    const q = text.trim() || undefined;
    if (q === params.q) return;
    const timer = setTimeout(() => void navigate({ search: (p: SearchParams) => clean({ ...p, q, page: undefined }), replace: true }), DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [text, params.q, navigate]);

  const set = (next: SearchParams) => void navigate({ search: clean(next) });

  // "/" focuses the search box from anywhere on the page (doc 08 keyboard).
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== "/" || e.ctrlKey || e.metaKey || e.altKey) return;
      const target = e.target as HTMLElement | null;
      if (target && (target.isContentEditable || ["INPUT", "TEXTAREA", "SELECT"].includes(target.tagName))) return;
      e.preventDefault();
      inputRef.current?.focus();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, []);

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-2xl font-semibold">{t("search.title")}</h1>
        <div className="flex flex-wrap items-center gap-1" data-help-scope>
          <SavedSearches params={params} onOpen={set} />
          <HelpButton topic="candidates.saved" label={t("search.saved")} />
        </div>
      </div>
      <div className="flex flex-col gap-2">
        <div className="relative">
          <Search className="pointer-events-none absolute start-3 top-1/2 size-4 -translate-y-1/2 text-muted-foreground" aria-hidden />
          <Input
            ref={inputRef}
            type="search"
            value={text}
            onChange={(e) => setText(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === "Escape") setText("");
              if (e.key === "ArrowDown" || e.key === "Enter") {
                e.preventDefault();
                (document.querySelector("[data-hit-index='0']") as HTMLElement | null)?.focus();
              }
            }}
            maxLength={200}
            placeholder={params.deep ? t("search.deepPlaceholder") : t("search.placeholder")}
            aria-label={t("search.label")}
            className="h-11 ps-9 text-base"
            autoFocus
          />
        </div>
        <div className="flex flex-wrap items-center gap-x-4 gap-y-1 text-sm">
          <HelpButton topic="candidates.search" label={t("search.label")} />
          <label className="inline-flex items-center gap-2">
            <input type="checkbox" checked={!!params.deep} onChange={(e) => set({ ...params, deep: e.target.checked || undefined, page: undefined })} />
            {t("search.deep")}
            <HelpButton topic="candidates.deep" label={t("search.deep")} />
          </label>
          <span className="text-xs text-muted-foreground">{t("search.fairUse")}</span>
        </div>
      </div>
      {params.deep ? <DeepResults text={params.q ?? ""} page={params.page ?? 1} onPage={(page) => set({ ...params, page: page > 1 ? page : undefined })} /> : (
        <div className="grid gap-6 lg:grid-cols-[17rem_1fr]">
          <Filters params={params} set={set} staff={staff} />
          <Results params={params} set={set} showFit={staff} />
        </div>
      )}
    </div>
  );
}

// ---- export (Admins and Recruiters; audited) ----------------------------------------------------------

function ExportButton({ request, total }: { request: Schemas["SearchRequest"]; total: number }) {
  const { t } = useTranslation();
  const { data: me } = useMe();
  const capped = me?.role !== "Admin" && total > RECRUITER_EXPORT_MAX;
  const run = useMutation({
    mutationFn: () => exportCandidates({ ...request, page: 1 }),
    onSuccess: (file) => saveBlob(file.blob, file.fileName),
  });
  return (
    <span className="flex flex-wrap items-center gap-1" data-help-scope>
      <Button size="sm" variant="outline" disabled={run.isPending || total === 0} onClick={() => run.mutate()}>
        <Download className="size-4" aria-hidden /> {run.isPending ? t("search.exporting") : t("search.export")}
      </Button>
      <HelpButton topic="candidates.export" label={t("search.export")} />
      {capped && <span className="text-xs text-muted-foreground">{t("search.exportCapped", { max: RECRUITER_EXPORT_MAX })}</span>}
      {run.data && run.data.rows < run.data.total && !capped && (
        <span role="status" className="text-xs text-muted-foreground">{t("search.exportTruncated", { rows: run.data.rows, total: run.data.total })}</span>
      )}
      {run.isError && <span role="alert" className="text-xs text-danger">{run.error instanceof ApiError && run.error.status === 503 ? t("search.unavailable") : run.error.message}</span>}
    </span>
  );
}

// ---- results ------------------------------------------------------------------------------------------

function Results({ params, set, showFit }: { params: SearchParams; set: (p: SearchParams) => void; showFit: boolean }) {
  const sorted = splitSort(params.sort);
  const fid = useId(); // labels point at their control: nested, they would name the help button first
  const { t } = useTranslation();
  const request = useMemo(() => toSearchRequest(params), [params]);
  const search = useQuery(candidateSearchQuery(request));
  const result = search.data;
  const hits = result?.hits ?? [];
  const listRef = useRef<HTMLDivElement>(null);
  const navigate = useNavigate();
  const virtualizer = useWindowVirtualizer({ count: hits.length, estimateSize: () => 112, overscan: 8, scrollMargin: listRef.current?.offsetTop ?? 0 });
  // Admins pick people to erase (doc 06 §8, ADR 0028); a new search starts a new selection.
  const { data: me } = useMe();
  const admin = me?.role === "Admin";
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [erasing, setErasing] = useState(false);
  const [erased, setErased] = useState<{ erased: number; blockedSenders: number } | null>(null);
  useEffect(() => setSelected(new Set()), [request]);
  const allOnPage = hits.length > 0 && hits.every((h) => selected.has(h.id));
  const toggle = (id: string) =>
    setSelected((s) => {
      const next = new Set(s);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });

  if (search.isError) {
    const unavailable = search.error instanceof ApiError && search.error.status === 503;
    return <Alert variant="error">{unavailable ? t("search.unavailable") : t("common.error")}</Alert>;
  }

  const total = Number(result?.total ?? 0);
  const page = Number(result?.page ?? 1);
  const totalPages = Number(result?.totalPages ?? 1);
  const move = (from: number, delta: number) => {
    const next = Math.min(hits.length - 1, Math.max(0, from + delta));
    virtualizer.scrollToIndex(next, { align: "auto" });
    requestAnimationFrame(() => (document.querySelector(`[data-hit-index='${next}']`) as HTMLElement | null)?.focus());
  };

  return (
    <section aria-label={t("search.results")} className="flex min-w-0 flex-col gap-3">
      <div className="flex flex-wrap items-center justify-between gap-2 text-sm">
        <p aria-live="polite" data-testid="search-summary" className={cn("text-muted-foreground", search.isFetching && "opacity-60")}>
          {result ? t("search.summary", { count: total, ms: Number(result.processingTimeMs) }) : t("common.loading")}
        </p>
        <div className="flex flex-wrap items-center gap-3">
          {showFit && <ExportButton request={request} total={total} />}
          <label className="flex items-center gap-2" htmlFor={`${fid}-sort`}>
            <span className="flex items-center gap-1 text-muted-foreground">
              {t("search.sort")} <HelpButton topic="candidates.sort" label={t("search.sort")} />
            </span>
            <Select
              id={`${fid}-sort`}
              className="h-8 w-auto"
              value={sorted?.field ?? "relevance"}
              onChange={(e) => set({ ...params, sort: e.target.value === "relevance" ? undefined : `${e.target.value}:${sorted?.dir ?? "desc"}`, page: undefined })}
            >
              <option value="relevance">{t("search.sorts.relevance")}</option>
              {SORT_FIELDS.filter((f) => showFit || f !== "best_fit_score").map((f) => (
                <option key={f} value={f}>
                  {t(`search.sorts.${f}`)}
                </option>
              ))}
            </Select>
          </label>
          {/* Relevance has no direction: the best match is always first. */}
          <Button
            variant="outline"
            size="sm"
            className="h-8 px-2"
            disabled={!sorted}
            aria-label={`${t("sort.direction")}: ${sorted?.dir === "asc" ? t("sort.ascending") : t("sort.descending")}`}
            title={sorted?.dir === "asc" ? t("sort.ascendingHint") : t("sort.descendingHint")}
            data-testid="sort-direction"
            onClick={() => sorted && set({ ...params, sort: `${sorted.field}:${sorted.dir === "asc" ? "desc" : "asc"}`, page: undefined })}
          >
            {sorted?.dir === "asc" ? <ArrowUp className="size-4" aria-hidden /> : <ArrowDown className="size-4" aria-hidden />}
            <span className="hidden sm:inline">{sorted?.dir === "asc" ? t("sort.ascending") : t("sort.descending")}</span>
          </Button>
        </div>
      </div>
      {admin && hits.length > 0 && (
        <div className="flex flex-wrap items-center gap-3 rounded-md border border-border bg-muted/40 px-3 py-2 text-sm" data-testid="candidates-bulk" data-help-scope>
          <label className="flex items-center gap-2">
            <input type="checkbox" checked={allOnPage} onChange={() => setSelected(allOnPage ? new Set() : new Set(hits.map((h) => h.id)))} />
            {t("search.selectPage")}
          </label>
          <span className="tabular-nums text-muted-foreground" aria-live="polite">
            {t("search.selected", { count: selected.size })}
          </span>
          <Button size="sm" variant="outline" className="ms-auto border-danger/40 text-danger" disabled={selected.size === 0} onClick={() => setErasing(true)} data-testid="candidates-erase">
            {t("candidates.erase.eraseSelected")}
          </Button>
          <HelpButton topic="candidate.erase-many" label={t("candidates.erase.eraseSelected")} />
        </div>
      )}
      {erasing && selected.size > 0 && (
        <EraseCandidates
          ids={[...selected]}
          onCancel={() => setErasing(false)}
          onDone={(r) => {
            setErasing(false);
            setSelected(new Set());
            setErased(r);
          }}
        />
      )}
      {erased && (
        <Alert variant="success">
          {t("candidates.erase.manyDone", { erased: erased.erased })} {erased.blockedSenders > 0 && t("candidates.erase.manyBlocked", { count: erased.blockedSenders })}
        </Alert>
      )}
      {result && hits.length === 0 && <p className="rounded-md border border-dashed border-border p-6 text-center text-sm text-muted-foreground">{t("search.noResults")}</p>}
      <div ref={listRef} role="list" style={{ height: virtualizer.getTotalSize(), position: "relative" }}>
        {virtualizer.getVirtualItems().map((item) => {
          const hit = hits[item.index]!;
          return (
            <div
              key={hit.id}
              ref={virtualizer.measureElement}
              data-index={item.index}
              role="listitem"
              className="absolute inset-x-0 pb-2"
              style={{ transform: `translateY(${item.start - virtualizer.options.scrollMargin}px)` }}
            >
              <div className="flex items-start gap-2">
                {admin && (
                  <input
                    type="checkbox"
                    className="mt-4"
                    checked={selected.has(hit.id)}
                    onChange={() => toggle(hit.id)}
                    aria-label={t("search.selectOne", { name: hit.fullName ?? hit.code })}
                    data-testid="search-hit-select"
                  />
                )}
                <div className="min-w-0 flex-1">
                  <HitRow
                    hit={hit}
                    index={item.index}
                    showFit={showFit}
                    onKey={(e) => {
                      if (e.key === "j" || e.key === "ArrowDown") (e.preventDefault(), move(item.index, 1));
                      if (e.key === "k" || e.key === "ArrowUp") (e.preventDefault(), move(item.index, -1));
                      if (e.key === "Enter") void navigate({ to: "/candidates/$candidateId", params: { candidateId: hit.id } });
                      if (e.key === "Escape") (document.querySelector("input[type=search]") as HTMLElement | null)?.focus();
                    }}
                  />
                </div>
              </div>
            </div>
          );
        })}
      </div>
      {totalPages > 1 && (
        <nav className="flex items-center justify-center gap-3 text-sm" aria-label={t("search.pages")}>
          <Button variant="outline" size="sm" disabled={page <= 1} onClick={() => set({ ...params, page: page > 2 ? page - 1 : undefined })}>
            <ChevronLeft className="size-4" aria-hidden /> {t("search.previous")}
          </Button>
          <span>{t("search.page", { page, pages: Math.min(totalPages, Math.floor(5000 / PAGE_SIZE)) })}</span>
          <Button variant="outline" size="sm" disabled={page >= totalPages || page * PAGE_SIZE >= 5000} onClick={() => set({ ...params, page: page + 1 })}>
            {t("search.next")} <ChevronRight className="size-4" aria-hidden />
          </Button>
        </nav>
      )}
    </section>
  );
}

function HitRow({ hit, index, showFit, onKey }: { hit: SearchHit; index: number; showFit: boolean; onKey: (e: React.KeyboardEvent) => void }) {
  const { t } = useTranslation();
  const h = hit.highlights as Record<string, { text: string; match: boolean }[]> | undefined;
  return (
    <Link
      to="/candidates/$candidateId"
      params={{ candidateId: hit.id }}
      data-hit-index={index}
      data-testid="search-hit"
      onKeyDown={onKey}
      className="block rounded-lg border border-border bg-background p-3 hover:border-primary/60 focus-visible:outline-2 focus-visible:outline-primary"
    >
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <div className="flex min-w-0 flex-wrap items-baseline gap-2">
          <Highlighted segments={h?.full_name} fallback={hit.fullName ?? t("candidates.unnamed")} className="font-medium" />
          <span className="font-mono text-xs text-muted-foreground">{hit.code}</span>
          <StatusBadge status={hit.status} />
        </div>
        <div className="flex items-center gap-3 text-xs text-muted-foreground">
          {showFit && hit.bestFitScore !== null && hit.bestFitScore !== undefined && <FitStars score={hit.bestFitScore} />}
          <span title={t("search.lastSeen")}>
            <ShortDate iso={hit.lastSeenAt} />
          </span>
        </div>
      </div>
      <Highlighted segments={h?.headline} fallback={hit.headline} className="mt-0.5 block truncate text-sm text-muted-foreground" />
      <div className="mt-2 flex flex-wrap items-center gap-1.5 text-xs">
        {hit.skills.slice(0, 6).map((s) => (
          <Badge key={s}>{s}</Badge>
        ))}
        {hit.yearsExperience !== null && hit.yearsExperience !== undefined && <span className="ms-1">{t("search.years", { count: Number(hit.yearsExperience) })}</span>}
        {hit.educationLevel && <span>· {t(`education.${hit.educationLevel}`, { defaultValue: hit.educationLevel })}</span>}
        {hit.locationCity && <span>· {hit.locationCity}</span>}
        {Number(hit.timesReceived) > 1 && <span>· {t("search.timesReceived", { count: Number(hit.timesReceived) })}</span>}
        {hit.jobs.map((j) => (
          <Badge key={j.id} variant="degraded">
            {j.label}
          </Badge>
        ))}
      </div>
    </Link>
  );
}

// ---- filters ------------------------------------------------------------------------------------------

function Filters({ params, set, staff }: { params: SearchParams; set: (p: SearchParams) => void; staff: boolean }) {
  const fid = useId(); // labels point at their control: nested, they would name the help button first
  const { t } = useTranslation();
  // Facet counts come with the same (cached) search the results use.
  const search = useQuery(candidateSearchQuery(toSearchRequest(params)));
  const facets = (search.data?.facets ?? {}) as Record<string, Record<string, number>>;
  const jobs = useQuery(jobsQuery(undefined, ""));
  const num = (v: string) => (v.trim() === "" ? undefined : Number(v));

  return (
    <aside aria-label={t("search.filters")} className="flex flex-col gap-4" data-help-scope>
      {hasFilters(params) && (
        <Button variant="ghost" size="sm" className="self-start" onClick={() => set({ q: params.q, sort: params.sort })}>
          <X className="size-4" aria-hidden /> {t("search.clear")}
        </Button>
      )}
      <FacetGroup name="skills" label={t("search.facets.skills")} facets={facets} params={params} set={set} searchable>
        <label className="flex items-center gap-2 text-xs text-muted-foreground">
          <input type="checkbox" checked={params.mode === "any"} onChange={(e) => set({ ...params, mode: e.target.checked ? "any" : undefined, page: undefined })} />
          {t("search.anySkill")}
          <HelpButton topic="candidates.anySkill" label={t("search.anySkill")} />
        </label>
      </FacetGroup>
      <FacetGroup name="titles_normalized" label={t("search.facets.titles")} facets={facets} params={params} set={set} />
      <fieldset className="flex flex-col gap-2">
        <legend className="mb-1 flex items-center gap-1 text-sm font-medium">
          {t("search.yearsRange")} <HelpButton topic="candidates.years" label={t("search.yearsRange")} />
        </legend>
        <div className="flex items-center gap-2">
          <Input type="number" min={0} max={80} step={0.5} aria-label={t("search.yearsMin")} placeholder={t("search.min")} value={params.yMin ?? ""}
            onChange={(e) => set({ ...params, yMin: num(e.target.value), page: undefined })} />
          <span aria-hidden>–</span>
          <Input type="number" min={0} max={80} step={0.5} aria-label={t("search.yearsMax")} placeholder={t("search.max")} value={params.yMax ?? ""}
            onChange={(e) => set({ ...params, yMax: num(e.target.value), page: undefined })} />
        </div>
      </fieldset>
      <label className="flex flex-col gap-1 text-sm" htmlFor={`${fid}-edu`}>
        <span className="flex items-center gap-1 font-medium">
          {t("search.educationMin")} <HelpButton topic="candidates.education" label={t("search.educationMin")} />
        </span>
        <Select id={`${fid}-edu`} value={params.edu ?? ""} onChange={(e) => set({ ...params, edu: num(e.target.value), page: undefined })}>
          <option value="">{t("search.any")}</option>
          {EDUCATION_LEVELS.map((level, i) => (
            <option key={level} value={i + 1}>
              {t(`education.${level}`)}
            </option>
          ))}
        </Select>
      </label>
      <FacetGroup name="degree_fields" label={t("search.facets.fields")} facets={facets} params={params} set={set} />
      <FacetGroup name="languages" label={t("search.facets.languages")} facets={facets} params={params} set={set} />
      <FacetGroup name="location_city" label={t("search.facets.cities")} facets={facets} params={params} set={set} />
      <label className="flex flex-col gap-1 text-sm" htmlFor={`${fid}-job`}>
        <span className="flex items-center gap-1 font-medium">
          {t("search.appliedJob")} <HelpButton topic="candidates.job" label={t("search.appliedJob")} />
        </span>
        <Select id={`${fid}-job`} value={params.jobs?.[0] ?? ""} onChange={(e) => set({ ...params, jobs: e.target.value ? [e.target.value] : undefined, page: undefined })}>
          <option value="">{t("search.anyJob")}</option>
          {(jobs.data ?? []).map((j) => (
            <option key={j.id} value={j.id}>
              {j.title} · {j.code}
            </option>
          ))}
        </Select>
      </label>
      <fieldset className="flex flex-col gap-2">
        <legend className="mb-1 flex items-center gap-1 text-sm font-medium">
          {t("search.receivedDate")} <HelpButton topic="candidates.received" label={t("search.receivedDate")} />
        </legend>
        <Input type="date" aria-label={t("search.receivedFrom")} value={params.from ?? ""} onChange={(e) => set({ ...params, from: e.target.value || undefined, page: undefined })} />
        <Input type="date" aria-label={t("search.receivedTo")} value={params.to ?? ""} onChange={(e) => set({ ...params, to: e.target.value || undefined, page: undefined })} />
      </fieldset>
      {staff && (
        <label className="flex flex-col gap-1 text-sm" htmlFor={`${fid}-fit`}>
          <span className="flex items-center gap-1 font-medium">
            {t("search.minFit")} <HelpButton topic="candidates.fit" label={t("search.minFit")} />
          </span>
          <Input id={`${fid}-fit`} type="number" min={1} max={100} value={params.fit ?? ""} onChange={(e) => set({ ...params, fit: num(e.target.value), page: undefined })} />
        </label>
      )}
      <FacetGroup name="certifications" label={t("search.facets.certifications")} facets={facets} params={params} set={set} />
      <FacetGroup name="status" label={t("search.facets.status")} facets={facets} params={params} set={set} translate="candidates.status" />
      <FacetGroup name="tags" label={t("search.facets.tags")} facets={facets} params={params} set={set} />
    </aside>
  );
}

function FacetGroup({
  name, label, facets, params, set, searchable, translate, children,
}: {
  name: string; label: string; facets: Record<string, Record<string, number>>; params: SearchParams; set: (p: SearchParams) => void;
  searchable?: boolean; translate?: string; children?: React.ReactNode;
}) {
  const { t } = useTranslation();
  const [more, setMore] = useState(false);
  const [filter, setFilter] = useState("");
  const key: FacetKey = FACET_KEYS[name]!;
  const selected = (params[key] as string[] | undefined) ?? [];
  const counts = facets[name] ?? {};
  const values = Object.entries(counts)
    .filter(([v]) => !selected.includes(v))
    .filter(([v]) => !filter || v.toLowerCase().includes(filter.toLowerCase()))
    .sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]));
  if (values.length === 0 && selected.length === 0) return null;
  const shown = more ? values.slice(0, 100) : values.slice(0, 8);
  const labelOf = (v: string) => (translate ? t(`${translate}.${v}`, { defaultValue: v }) : v);

  return (
    <fieldset className="flex flex-col gap-1" data-testid={`facet-${name}`}>
      <legend className="mb-1 flex items-center gap-1 text-sm font-medium">
        {label} <HelpButton topic={`candidates.facet-${name}`} label={label} />
      </legend>
      {children}
      {searchable && Object.keys(counts).length > 8 && (
        <Input className="h-8" value={filter} onChange={(e) => setFilter(e.target.value)} placeholder={t("search.filterValues")} aria-label={t("search.filterValuesOf", { name: label })} />
      )}
      {[...selected.map((v) => [v, counts[v] ?? 0] as const), ...shown].map(([value, count]) => (
        <label key={value} className="flex items-center justify-between gap-2 text-sm">
          <span className="flex min-w-0 items-center gap-2">
            <input type="checkbox" checked={selected.includes(value)} onChange={() => set(toggleValue(params, key, value))} />
            <span className="truncate">{labelOf(value)}</span>
          </span>
          <span className="tabular-nums text-xs text-muted-foreground">{count}</span>
        </label>
      ))}
      {values.length > 8 && (
        <button type="button" className="self-start text-xs text-primary hover:underline" onClick={() => setMore(!more)}>
          {more ? t("search.fewer") : t("search.more", { count: values.length - 8 })}
        </button>
      )}
    </fieldset>
  );
}

// ---- saved searches -----------------------------------------------------------------------------------

function SavedSearches({ params, onOpen }: { params: SearchParams; onOpen: (p: SearchParams) => void }) {
  const { t } = useTranslation();
  const aid = useId();
  const queryClient = useQueryClient();
  const saved = useQuery(savedSearchesQuery());
  const [naming, setNaming] = useState(false);
  const [name, setName] = useState("");
  const [alert, setAlert] = useState(false);
  const refresh = () => queryClient.invalidateQueries({ queryKey: ["search", "saved"] });
  const save = useMutation({
    mutationFn: () => call(() => api.POST("/api/search/saved", { body: { name: name.trim(), query: toSearchRequest(params, []), alert } })),
    onSuccess: async () => {
      setNaming(false);
      setName("");
      setAlert(false);
      await refresh();
    },
  });
  const remove = useMutation({
    mutationFn: (id: string) => call(() => api.DELETE("/api/search/saved/{id}", { params: { path: { id } } })),
    onSuccess: refresh,
  });
  const toggleAlert = useMutation({
    mutationFn: (s: Schemas["SavedSearchView"]) =>
      call(() => api.PUT("/api/search/saved/{id}", { params: { path: { id: s.id } }, body: { name: s.name, query: s.query, alert: !s.alert } })),
    onSuccess: refresh,
  });
  const seen = useMutation({
    mutationFn: (id: string) => call(() => api.POST("/api/search/saved/{id}/seen", { params: { path: { id } } })),
    onSuccess: refresh,
  });
  const list = saved.data ?? [];
  const open = (s: Schemas["SavedSearchView"]) => {
    if (s.alert) seen.mutate(s.id);
    onOpen(fromSearchRequest(s.query));
  };

  // A digest link (?saved=id) opens that search once the list is loaded.
  const pending = params.saved;
  useEffect(() => {
    if (!pending || !saved.data) return;
    const s = saved.data.find((x) => x.id === pending);
    if (s) open(s);
    else onOpen({ ...params, saved: undefined });
  }, [pending, saved.data]);
  const newTotal = list.reduce((sum, s) => sum + Number(s.newCount ?? 0), 0);

  return (
    <div className="flex flex-wrap items-center gap-2">
      {list.length > 0 && (
        <Select
          className="h-8 w-auto"
          aria-label={t("search.saved")}
          value=""
          onChange={(e) => {
            const s = list.find((x) => x.id === e.target.value);
            if (s) open(s);
          }}
        >
          <option value="">{t("search.savedPick", { count: list.length })}</option>
          {list.map((s) => (
            <option key={s.id} value={s.id}>
              {Number(s.newCount ?? 0) > 0 ? t("search.savedNew", { name: s.name, count: Number(s.newCount) }) : s.name}
            </option>
          ))}
        </Select>
      )}
      {newTotal > 0 && (
        <Badge variant="healthy" data-testid="saved-new">
          {t("search.newBadge", { count: newTotal })}
        </Badge>
      )}
      {naming ? (
        <form
          className="flex items-center gap-2"
          onSubmit={(e) => {
            e.preventDefault();
            if (name.trim()) save.mutate();
          }}
        >
          <Input className="h-8 w-48" autoFocus maxLength={100} value={name} onChange={(e) => setName(e.target.value)} aria-label={t("search.saveName")} placeholder={t("search.saveName")} />
          <label className="inline-flex items-center gap-1 text-xs" htmlFor={`${aid}-alert`}>
            <input id={`${aid}-alert`} type="checkbox" checked={alert} onChange={(e) => setAlert(e.target.checked)} />
            {t("search.alert")}
          </label>
          <HelpButton topic="candidates.alerts" label={t("search.alert")} />
          <Button size="sm" type="submit" disabled={save.isPending || !name.trim()}>
            {t("common.save")}
          </Button>
          <Button size="sm" variant="ghost" type="button" onClick={() => setNaming(false)}>
            {t("common.cancel")}
          </Button>
        </form>
      ) : (
        <Button size="sm" variant="outline" onClick={() => setNaming(true)}>
          <Bookmark className="size-4" aria-hidden /> {t("search.save")}
        </Button>
      )}
      {save.isError && <span role="alert" className="text-xs text-danger">{save.error instanceof ApiError && save.error.status === 409 ? t("search.nameTaken") : save.error.message}</span>}
      {toggleAlert.isError && <span role="alert" className="text-xs text-danger">{toggleAlert.error.message}</span>}
      {list.length > 0 && (
        <details className="text-xs">
          <summary className="cursor-pointer text-muted-foreground">{t("search.manageSaved")}</summary>
          <ul className="mt-1 flex flex-col gap-1">
            {list.map((s) => (
              <li key={s.id} className="flex items-center gap-2">
                <span>{s.name}</span>
                <label className="inline-flex items-center gap-1 text-muted-foreground" htmlFor={`${aid}-alert-${s.id}`}>
                  <input id={`${aid}-alert-${s.id}`} type="checkbox" checked={s.alert} disabled={toggleAlert.isPending} onChange={() => toggleAlert.mutate(s)} />
                  {t("search.alertShort")}
                </label>
                <Button size="sm" variant="ghost" className="h-6 px-1" onClick={() => remove.mutate(s.id)} aria-label={t("search.deleteSaved", { name: s.name })}>
                  <X className="size-3" aria-hidden />
                </Button>
              </li>
            ))}
          </ul>
        </details>
      )}
    </div>
  );
}

// ---- deep text ----------------------------------------------------------------------------------------

function DeepResults({ text, page, onPage }: { text: string; page: number; onPage: (page: number) => void }) {
  const { t } = useTranslation();
  const ready = text.trim().length >= 3;
  const search = useQuery({ ...textSearchQuery(text.trim(), page), enabled: ready });
  if (!ready) return <p className="text-sm text-muted-foreground">{t("search.deepHint")}</p>;
  if (search.isError) {
    const tooBroad = search.error instanceof ApiError && search.error.status === 422;
    return <Alert variant="error">{tooBroad ? t("search.tooBroad") : search.error instanceof ApiError && search.error.status === 429 ? t("search.slowDown") : t("common.error")}</Alert>;
  }
  const hits = search.data?.hits ?? [];
  return (
    <section aria-label={t("search.results")} className={cn("flex flex-col gap-2", search.isFetching && "opacity-70")}>
      {search.data && hits.length === 0 && <p className="text-sm text-muted-foreground">{t("search.noResults")}</p>}
      {hits.map((h) => (
        <Card key={h.candidateId}>
          <CardContent className="p-3">
            <Link to="/candidates/$candidateId" params={{ candidateId: h.candidateId }} search={{ tab: "cv" }} className="font-medium hover:underline" data-testid="deep-hit">
              {h.fullName ?? t("candidates.unnamed")}
            </Link>{" "}
            <span className="font-mono text-xs text-muted-foreground">{h.code}</span>
            <p className="mt-1 text-sm text-muted-foreground">
              … <Highlighted segments={h.snippet} /> …
            </p>
          </CardContent>
        </Card>
      ))}
      {(page > 1 || search.data?.hasMore) && (
        <div className="flex justify-center gap-3">
          <Button variant="outline" size="sm" disabled={page <= 1} onClick={() => onPage(page - 1)}>
            {t("search.previous")}
          </Button>
          <Button variant="outline" size="sm" disabled={!search.data?.hasMore} onClick={() => onPage(page + 1)}>
            {t("search.next")}
          </Button>
        </div>
      )}
    </section>
  );
}
