import { queryOptions } from "@tanstack/react-query";
import { api, call, type Schemas } from "./client";

export type SearchStatus = Schemas["SearchStatus"];
export type TextSegment = Schemas["TextSegment"];

/** Admin → Pipeline: the search index for this organization (doc 05 §4). */
export const searchStatusQuery = () =>
  queryOptions({
    queryKey: ["admin", "pipeline", "search"],
    queryFn: () => call(() => api.GET("/api/admin/search")),
    refetchInterval: (q) => (q.state.data && (Number(q.state.data.pendingChanges) > 0 || q.state.data.rebuildQueued) ? 3000 : 30_000),
  });

export const requestReindex = () => call(() => api.POST("/api/admin/search/reindex"));

/** Highlighted text as plain strings with match flags: rendered as text, never as HTML. */
export function segmentText(segments: readonly TextSegment[] | undefined): string {
  return (segments ?? []).map((s) => s.text).join("");
}

/** How the index looks: unavailable, catching up, rebuilding, or up to date. */
export function searchState(status: SearchStatus | undefined): "unknown" | "unavailable" | "rebuilding" | "catching-up" | "ready" {
  if (!status) return "unknown";
  if (!status.available) return "unavailable";
  if (status.rebuildQueued) return "rebuilding";
  if (Number(status.pendingChanges) > 0) return "catching-up";
  return "ready";
}
