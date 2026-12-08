import { queryOptions } from "@tanstack/react-query";
import { api, call, type Schemas } from "./client";

export type PipelineSummary = Schemas["PipelineSummary"];
export type PipelineAttachmentRow = Schemas["PipelineAttachmentRow"];
export type FailedJobRow = Schemas["FailedJobRow"];

/** Attachment states shown on Admin → Pipeline, in pipeline order (doc 01 §3). */
export const ATTACHMENT_STATUSES = ["Pending", "Downloaded", "Scanned", "Extracted", "Resolved", "Ignored", "Rejected", "Infected", "Failed"] as const;
export type AttachmentStatus = (typeof ATTACHMENT_STATUSES)[number];

export const PIPELINE_STAGES = [
  "message.attachments",
  "attachment.fetch",
  "attachment.scan",
  "attachment.extract",
  "attachment.resolve",
  "document.llm_extract",
  "candidate.profile",
  "application.score",
  "job.rescore",
  "llm.provider_test",
  "search.reindex",
] as const;

export const pipelineSummaryQuery = () =>
  queryOptions({
    queryKey: ["admin", "pipeline", "summary"],
    queryFn: () => call(() => api.GET("/api/admin/pipeline/summary")),
    // The stages run in the Worker: refresh quickly while work is queued.
    refetchInterval: (q) => (busy(q.state.data) ? 3000 : 30_000),
  });

export const pipelineAttachmentsQuery = (status: AttachmentStatus | "alerts") =>
  queryOptions({
    queryKey: ["admin", "pipeline", "attachments", status],
    queryFn: () =>
      call(() =>
        api.GET("/api/admin/pipeline/attachments", {
          params: { query: status === "alerts" ? { unacknowledged: true } : { status } },
        }),
      ),
    refetchInterval: 30_000,
  });

export const failedJobsQuery = () =>
  queryOptions({
    queryKey: ["admin", "pipeline", "jobs", "failed"],
    queryFn: () => call(() => api.GET("/api/admin/pipeline/jobs/failed")),
    refetchInterval: 30_000,
  });

/** Whether anything is waiting or running (drives the refresh rate). */
export function busy(summary: Pick<PipelineSummary, "stages"> | undefined): boolean {
  return !!summary?.stages.some((s) => Number(s.pending) > 0 || Number(s.running) > 0);
}

export function statusVariant(status: string): "healthy" | "degraded" | "unhealthy" | "neutral" {
  switch (status) {
    case "Extracted":
    case "Resolved":
      return "healthy";
    case "Infected":
    case "Failed":
      return "unhealthy";
    case "Rejected":
      return "degraded";
    default:
      return "neutral";
  }
}

/** File sizes for people: 1.2 MB, 340 KB. */
export function formatSize(size: number | string): string {
  const bytes = Number(size);
  if (bytes <= 0) return "—";
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${Math.round(bytes / 1024)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}
