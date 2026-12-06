import type { SearchRequest } from "@/api/candidates";

/**
 * The reservoir search screen's state, kept entirely in the URL (doc 08: shareable and back-button safe).
 * Short keys keep links readable; every value is checked, so a hand-edited link cannot break the page.
 */
export interface SearchParams {
  q?: string;
  skills?: string[];
  mode?: "all" | "any";
  edu?: number;
  yMin?: number;
  yMax?: number;
  langs?: string[];
  titles?: string[];
  cities?: string[];
  certs?: string[];
  fields?: string[];
  jobs?: string[];
  status?: string[];
  tags?: string[];
  from?: string;
  to?: string;
  fit?: number;
  sort?: string;
  page?: number;
  /** Exact phrase in CV text (doc 05 §5) instead of the reservoir search. */
  deep?: boolean;
  /** Opens a saved search by id (the alert digest's links, ADR 0020); replaced by its query once loaded. */
  saved?: string;
}

/** Fields the reservoir can be sorted by; a sort is "<field>:asc" or "<field>:desc" (no sort: relevance). */
export const SORT_FIELDS = ["last_seen_at", "first_seen_at", "years_experience", "best_fit_score", "times_received"] as const;
export type SortField = (typeof SORT_FIELDS)[number];

/** The field and direction of a sort value, or null for relevance. */
export function splitSort(sort: string | undefined): { field: SortField; dir: "asc" | "desc" } | null {
  const [field, dir] = (sort ?? "").split(":");
  return (SORT_FIELDS as readonly string[]).includes(field ?? "") && (dir === "asc" || dir === "desc") ? { field: field as SortField, dir } : null;
}
export const FACETS = ["skills", "titles_normalized", "education_level", "degree_fields", "languages", "location_city", "certifications", "status", "tags"];
export const PAGE_SIZE = 50;
const MAX_LIST = 20;
const DATE = /^\d{4}-\d{2}-\d{2}$/;
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function list(value: unknown, check: (s: string) => boolean = () => true): string[] | undefined {
  const raw = Array.isArray(value) ? value : typeof value === "string" ? [value] : [];
  const out = [...new Set(raw.filter((v): v is string => typeof v === "string").map((v) => v.trim()).filter((v) => v.length > 0 && v.length <= 200 && check(v)))];
  return out.length ? out.slice(0, MAX_LIST) : undefined;
}

function num(value: unknown, min: number, max: number): number | undefined {
  const n = typeof value === "number" ? value : typeof value === "string" && value.trim() !== "" ? Number(value) : NaN;
  return Number.isFinite(n) && n >= min && n <= max ? n : undefined;
}

function text(value: unknown, max: number): string | undefined {
  return typeof value === "string" && value.trim() !== "" ? value.slice(0, max) : undefined;
}

/** Router `validateSearch`: anything unknown or malformed is dropped. */
export function parseSearchParams(raw: Record<string, unknown>): SearchParams {
  const p: SearchParams = {
    q: text(raw.q, 200),
    skills: list(raw.skills),
    mode: raw.mode === "any" ? "any" : undefined,
    edu: num(raw.edu, 1, 5),
    yMin: num(raw.yMin, 0, 80),
    yMax: num(raw.yMax, 0, 80),
    langs: list(raw.langs),
    titles: list(raw.titles),
    cities: list(raw.cities),
    certs: list(raw.certs),
    fields: list(raw.fields),
    jobs: list(raw.jobs, (v) => GUID.test(v)),
    status: list(raw.status, (v) => ["Active", "DoNotContact", "Hired", "Blacklisted"].includes(v)),
    tags: list(raw.tags),
    from: typeof raw.from === "string" && DATE.test(raw.from) ? raw.from : undefined,
    to: typeof raw.to === "string" && DATE.test(raw.to) ? raw.to : undefined,
    fit: num(raw.fit, 1, 100),
    sort: typeof raw.sort === "string" && splitSort(raw.sort) ? raw.sort : undefined,
    page: num(raw.page, 2, 100),
    deep: raw.deep === true || raw.deep === "1" || raw.deep === "true" ? true : undefined,
    saved: typeof raw.saved === "string" && GUID.test(raw.saved) ? raw.saved : undefined,
  };
  return clean(p);
}

/** Drops empty keys so URLs stay short and equal states compare equal. */
export function clean(p: SearchParams): SearchParams {
  const out: Record<string, unknown> = {};
  for (const [k, v] of Object.entries(p)) {
    if (v === undefined || v === null || v === "" || (Array.isArray(v) && v.length === 0)) continue;
    out[k] = v;
  }
  return out as SearchParams;
}

/** The URL state → the API request (doc 05 §7). */
export function toSearchRequest(p: SearchParams, facets: string[] = FACETS): SearchRequest {
  return {
    q: p.q ?? null,
    filters: {
      skills: p.skills ?? null,
      skillsMode: p.mode ?? "all",
      educationMinRank: p.edu ?? null,
      degreeFields: p.fields ?? null,
      yearsMin: p.yMin ?? null,
      yearsMax: p.yMax ?? null,
      languages: p.langs ?? null,
      certifications: p.certs ?? null,
      titles: p.titles ?? null,
      cities: p.cities ?? null,
      jobIds: p.jobs ?? null,
      status: p.status ?? null,
      receivedFrom: p.from ?? null,
      receivedTo: p.to ?? null,
      minFitScore: p.fit ?? null,
      minQualityScore: null,
      tags: p.tags ?? null,
      hasFile: null,
    },
    sort: p.sort ?? "relevance",
    facets,
    page: p.page ?? 1,
    pageSize: PAGE_SIZE,
  };
}

/** A saved search's stored request → URL state (the reverse of {@link toSearchRequest}). */
export function fromSearchRequest(r: SearchRequest): SearchParams {
  const f = (r.filters ?? {}) as NonNullable<SearchRequest["filters"]> & Record<string, unknown>;
  return parseSearchParams({
    q: r.q,
    skills: f.skills,
    mode: f.skillsMode,
    edu: f.educationMinRank,
    yMin: f.yearsMin,
    yMax: f.yearsMax,
    langs: f.languages,
    titles: f.titles,
    cities: f.cities,
    certs: f.certifications,
    fields: f.degreeFields,
    jobs: f.jobIds,
    status: f.status,
    tags: f.tags,
    from: f.receivedFrom,
    to: f.receivedTo,
    fit: f.minFitScore,
    sort: r.sort,
  });
}

/** Adds or removes a facet value (and goes back to page 1). */
export function toggleValue(p: SearchParams, key: FacetKey, value: string): SearchParams {
  const current = (p[key] as string[] | undefined) ?? [];
  const next = current.includes(value) ? current.filter((v) => v !== value) : [...current, value].slice(0, MAX_LIST);
  return clean({ ...p, [key]: next, page: undefined });
}

export type FacetKey = "skills" | "langs" | "titles" | "cities" | "certs" | "fields" | "status" | "tags";

/** Which URL key filters by which Meili facet. */
export const FACET_KEYS: Record<string, FacetKey> = {
  skills: "skills",
  titles_normalized: "titles",
  languages: "langs",
  location_city: "cities",
  certifications: "certs",
  degree_fields: "fields",
  status: "status",
  tags: "tags",
};

/** Whether any filter (not the text) is set: shows "Clear filters". */
export function hasFilters(p: SearchParams): boolean {
  const { q: _q, sort: _s, page: _p, deep: _d, ...rest } = p;
  return Object.keys(clean(rest)).length > 0;
}
