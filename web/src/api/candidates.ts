import { keepPreviousData, queryOptions } from "@tanstack/react-query";
import type { SortState } from "@/lib/sort";
import { api, call, resetAntiforgery, toApiError, type Schemas } from "./client";

export type CandidateDetail = Schemas["CandidateDetail"];
export type CandidateApplication = Schemas["CandidateApplicationRow"];
export type EmailRow = Schemas["EmailRow"];
export type NoteRow = Schemas["NoteRow"];
export type ActivityRow = Schemas["ActivityRow"];
export type InboxRow = Schemas["InboxRow"];
export type ApplicantRow = Schemas["ApplicantRow"];
export type Dashboard = Schemas["Dashboard"];
export type SearchRequest = Schemas["SearchRequest"];
export type SearchResult = Schemas["SearchResult"];
export type SearchHit = Schemas["SearchHit"];
export type SavedSearch = Schemas["SavedSearchView"];
export type FitView = Schemas["FitView"];
export type CriterionResult = Schemas["CriterionResult"];

export const STAGES = ["New", "Shortlisted", "Interview", "Offer", "Hired", "Rejected", "Withdrawn"] as const;
export type Stage = (typeof STAGES)[number];
export const CANDIDATE_STATUSES = ["Active", "DoNotContact", "Hired", "Blacklisted"] as const;
export const EDUCATION_LEVELS = ["HighSchool", "Diploma", "Bachelor", "Master", "PhD"] as const;
export const CRITERION_STATUSES = ["met", "partial", "unmet", "unknown"] as const;

const path = (id: string) => ({ params: { path: { id } } });

export const candidateQuery = (id: string) =>
  queryOptions({
    queryKey: ["candidates", id, "detail"],
    queryFn: () => call(() => api.GET("/api/candidates/{id}", path(id))),
    retry: false,
  });

export const candidateApplicationsQuery = (id: string) =>
  queryOptions({
    queryKey: ["candidates", id, "applications"],
    queryFn: () => call(() => api.GET("/api/candidates/{id}/applications", path(id))),
  });

export const candidateEmailsQuery = (id: string) =>
  queryOptions({ queryKey: ["candidates", id, "emails"], queryFn: () => call(() => api.GET("/api/candidates/{id}/emails", path(id))) });

export const candidateNotesQuery = (id: string) =>
  queryOptions({ queryKey: ["candidates", id, "notes"], queryFn: () => call(() => api.GET("/api/candidates/{id}/notes", path(id))) });

export const candidateActivityQuery = (id: string) =>
  queryOptions({ queryKey: ["candidates", id, "activity"], queryFn: () => call(() => api.GET("/api/candidates/{id}/activity", path(id))) });

export const fitQuery = (jobId: string, applicationId: string) =>
  queryOptions({
    queryKey: ["fit", applicationId],
    queryFn: () => call(() => api.GET("/api/jobs/{jobId}/applications/{applicationId}/fit", { params: { path: { jobId, applicationId } } })),
  });

export const dashboardQuery = () =>
  queryOptions({ queryKey: ["dashboard"], queryFn: () => call(() => api.GET("/api/dashboard")), refetchInterval: 60_000 });

export const INBOX_FILTERS = ["All", "Backlog", "Live", "Suggested"] as const;
export type InboxFilter = (typeof INBOX_FILTERS)[number];
export const INBOX_PAGE = 200;

export type InboxSort = Exclude<Schemas["InboxSort"], null>;
export const INBOX_SORTS: InboxSort[] = ["Received", "Candidate", "City", "Subject", "Confidence"];
/** Each tab's own order when none is chosen: newest first, or the most confident suggestion first on Suggested. */
export const inboxDefaultSort = (filter: InboxFilter): SortState<InboxSort> => ({ by: filter === "Suggested" ? "Confidence" : "Received", dir: "desc" });

/** Narrowing of the unassigned list: text, one mailbox, a received-date range (yyyy-mm-dd, UTC days), one city of residence. */
export type InboxNarrow = { q?: string; source?: string; from?: string; to?: string; city?: string };

export const inboxQuery = (filter: InboxFilter = "All", offset = 0, sort: SortState<InboxSort> = inboxDefaultSort(filter), narrow: InboxNarrow = {}) =>
  queryOptions({
    queryKey: ["inbox", "unassigned", filter, offset, sort.by, sort.dir, narrow.q ?? "", narrow.source ?? "", narrow.from ?? "", narrow.to ?? "", narrow.city ?? ""],
    queryFn: () =>
      call(() =>
        api.GET("/api/applications/unassigned", {
          params: { query: { filter, offset, sort: sort.by, dir: sort.dir === "asc" ? "Asc" : "Desc", q: narrow.q || undefined, source: narrow.source || undefined, from: narrow.from || undefined, to: narrow.to || undefined, city: narrow.city || undefined } },
        }),
      ),
    placeholderData: keepPreviousData,
  });

export const bulkAssign = (applicationIds: string[], jobId: string) =>
  call(() => api.POST("/api/applications/bulk-assign", { body: { applicationIds, jobId } }));

export const acceptSuggestions = (applicationIds: string[]) =>
  call(() => api.POST("/api/applications/bulk-accept", { body: { applicationIds } }));

export const applicantsQuery = (jobId: string) =>
  queryOptions({
    queryKey: ["jobs", "applicants", jobId],
    queryFn: () => call(() => api.GET("/api/jobs/{jobId}/applicants", { params: { path: { jobId } } })),
  });

export const savedSearchesQuery = () =>
  queryOptions({ queryKey: ["search", "saved"], queryFn: () => call(() => api.GET("/api/search/saved")) });

/**
 * Search as you type (doc 08): each request is cancelled when the next one starts (TanStack Query passes an
 * AbortSignal), and the previous results stay on screen while the next ones load.
 */
export const candidateSearchQuery = (request: SearchRequest) =>
  queryOptions({
    queryKey: ["search", "candidates", request],
    queryFn: ({ signal }) => call(() => api.POST("/api/search/candidates", { body: request, signal })),
    placeholderData: keepPreviousData,
    staleTime: 15_000,
    retry: false,
  });

export const textSearchQuery = (text: string, page: number) =>
  queryOptions({
    queryKey: ["search", "text", text, page],
    queryFn: ({ signal }) => call(() => api.POST("/api/search/text", { body: { text, mode: "phrase", page, pageSize: 25 }, signal })),
    placeholderData: keepPreviousData,
    retry: false,
  });

export const setStage = (applicationId: string, stage: Stage) =>
  call(() => api.POST("/api/applications/{id}/stage", { params: { path: { id: applicationId } }, body: { stage } }));

export const suggestStage = (applicationId: string, stage: Stage) =>
  call(() => api.POST("/api/applications/{id}/suggestion", { params: { path: { id: applicationId } }, body: { stage } }));

export const assignApplication = (applicationId: string, jobId: string) =>
  call(() => api.POST("/api/applications/{id}/assign", { params: { path: { id: applicationId } }, body: { jobId } }));

/** The sanitized CV PDF as bytes for pdf.js (never shown by the browser's own viewer). */
export async function fetchCvPdf(candidateId: string, documentId: string, signal?: AbortSignal): Promise<ArrayBuffer> {
  const res = await fetch(`/api/candidates/${encodeURIComponent(candidateId)}/documents/${encodeURIComponent(documentId)}/pdf`, {
    credentials: "same-origin",
    signal,
  });
  if (!res.ok) {
    let code: string | undefined;
    try {
      code = ((await res.json()) as { code?: string }).code;
    } catch {
      code = undefined;
    }
    throw new CvFileError(res.status, code);
  }
  return res.arrayBuffer();
}

export class CvFileError extends Error {
  constructor(
    readonly status: number,
    readonly code: string | undefined,
  ) {
    super(`CV file unavailable (${status})`);
    this.name = "CvFileError";
  }
}

/** Score → 1–5 stars text for screen readers and compact lists. */
export function stars(rating: number | string | null | undefined): string {
  const n = Number(rating);
  return Number.isFinite(n) && n > 0 ? "★".repeat(Math.min(5, n)) + "☆".repeat(Math.max(0, 5 - n)) : "";
}

export function stageVariant(stage: string): "healthy" | "degraded" | "unhealthy" | "neutral" {
  if (stage === "Hired" || stage === "Offer") return "healthy";
  if (stage === "Interview" || stage === "Shortlisted") return "degraded";
  if (stage === "Rejected" || stage === "Withdrawn") return "unhealthy";
  return "neutral";
}

/** Recruiters get at most this many rows per export (doc 06 §4); Admins up to the search limit. */
export const RECRUITER_EXPORT_MAX = 500;

export interface CandidateExport {
  blob: Blob;
  fileName: string;
  rows: number;
  total: number;
}

/** The current search as CSV (Admins and Recruiters; audited by the server). */
export async function exportCandidates(body: Schemas["SearchRequest"]): Promise<CandidateExport> {
  const send = () => api.POST("/api/candidates/export", { body, parseAs: "blob" });
  let result = await send();
  if (!result.response.ok) {
    let err = toApiError(result.response.status, result.error);
    if (err.code === "antiforgery") {
      resetAntiforgery();
      result = await send();
      if (!result.response.ok) err = toApiError(result.response.status, result.error);
    }
    if (!result.response.ok) throw err;
  }
  const res = result.response;
  const disposition = res.headers.get("Content-Disposition") ?? "";
  const fileName = /filename="?([\w.-]+)"?/.exec(disposition)?.[1] ?? "candidates.csv";
  return {
    blob: result.data as Blob,
    fileName,
    rows: Number(res.headers.get("X-Export-Rows") ?? 0),
    total: Number(res.headers.get("X-Export-Total") ?? 0),
  };
}

/** Hands a downloaded file to the browser's save dialog. */
export function saveBlob(blob: Blob, fileName: string) {
  const url = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = url;
  a.download = fileName;
  a.rel = "noopener";
  document.body.append(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10_000);
}
