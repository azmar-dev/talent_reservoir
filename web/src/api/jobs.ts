import { keepPreviousData, queryOptions } from "@tanstack/react-query";
import type { SortState } from "@/lib/sort";
import { api, call, type Schemas } from "./client";

export type JobSummary = Schemas["JobSummary"];
export type JobDetail = Schemas["JobDetail"];
export type JobStatus = Exclude<Schemas["JobStatus"], null>;
export type JobRequest = Schemas["JobRequest"];

export const JOB_STATUSES: JobStatus[] = ["Open", "Draft", "Closed", "Legacy", "Archived"];
export const EMPLOYMENT_TYPES = ["FullTime", "PartTime", "Contract", "Temporary", "Internship"] as const;
export const SENIORITIES = ["Intern", "Junior", "Mid", "Senior", "Lead", "Manager", "Director", "Executive"] as const;

export type JobSort = Exclude<Schemas["JobSort"], null>;
/** Sorted in the database (before its 500-job cap): default newest Job ID first. */
/** `company`: a company's id, "group" for group-wide jobs only, or "" for all (ADR 0026). */
export const jobsQuery = (status: JobStatus | undefined, q: string, sort?: SortState<JobSort>, company = "") =>
  queryOptions({
    queryKey: ["jobs", "list", status ?? "all", q, sort?.by ?? "Code", sort?.dir ?? "desc", company],
    queryFn: () =>
      call(() =>
        api.GET("/api/jobs", {
          params: {
            query: { status, q: q || undefined, sort: sort?.by, dir: sort ? (sort.dir === "asc" ? "Asc" : "Desc") : undefined, company: company || undefined },
          },
        }),
      ),
    placeholderData: keepPreviousData,
  });

export const jobQuery = (id: string) =>
  queryOptions({
    queryKey: ["jobs", "detail", id],
    queryFn: () => call(() => api.GET("/api/jobs/{id}", { params: { path: { id } } })),
    retry: false,
  });

export const jobAccessQuery = (id: string) =>
  queryOptions({
    queryKey: ["jobs", "access", id],
    queryFn: () => call(() => api.GET("/api/jobs/{id}/access", { params: { path: { id } } })),
  });

export function statusVariant(status: JobStatus): "healthy" | "degraded" | "neutral" {
  return status === "Open" ? "healthy" : status === "Closed" ? "degraded" : "neutral";
}

/** "2026-12-03T00:00:00Z" → "2026-12-03" for date inputs and lists. */
export function dateOnly(iso: string | null | undefined): string {
  return iso ? iso.slice(0, 10) : "";
}

/** A date input's value → ISO midnight UTC, or null. */
export function fromDateInput(value: string): string | null {
  return /^\d{4}-\d{2}-\d{2}$/.test(value) ? `${value}T00:00:00Z` : null;
}

export type TextDraft = Schemas["TextDraftView"];
export const DRAFT_LANGUAGES = ["en", "ar", "ckb"] as const;
export type DraftLanguage = (typeof DRAFT_LANGUAGES)[number];

/** "Write with AI" (ADR 0024): asks the Worker for a draft, then waits for it (about a minute at most). */
export async function writeJobText(
  body: { title: string; department: string | null; location: string | null; employmentType: JobRequest["employmentType"]; seniority: JobRequest["seniority"]; language: DraftLanguage },
  signal: AbortSignal,
): Promise<TextDraft> {
  let draft = await call(() => api.POST("/api/jobs/text-drafts", { body }));
  for (let i = 0; i < 60 && draft.status === "Pending"; i++) {
    await new Promise((resolve) => setTimeout(resolve, 1500));
    if (signal.aborted) throw new DOMException("Cancelled", "AbortError");
    draft = await call(() => api.GET("/api/jobs/text-drafts/{id}", { params: { path: { id: draft.id } } }));
  }
  return draft;
}
