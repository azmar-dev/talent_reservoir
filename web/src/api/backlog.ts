import { queryOptions } from "@tanstack/react-query";
import type { TFunction } from "i18next";
import { api, call, type Schemas } from "@/api/client";

export type BacklogOverview = Schemas["BacklogOverview"];
export type ClusterRow = Schemas["ClusterRow"];

export const backlogQuery = () =>
  queryOptions({ queryKey: ["backlog", "overview"], queryFn: () => call(() => api.GET("/api/admin/backlog")), refetchInterval: 15_000 });

export const clustersQuery = () =>
  queryOptions({ queryKey: ["backlog", "clusters"], queryFn: () => call(() => api.GET("/api/admin/backlog/clusters")) });

export const startBacklog = () => call(() => api.POST("/api/admin/backlog/start"));
export const pauseBacklog = () => call(() => api.POST("/api/admin/backlog/pause"));
export const requestAttribution = () => call(() => api.POST("/api/admin/backlog/attribute"));
export const mapCluster = (keys: string[], jobId: string) => call(() => api.POST("/api/admin/backlog/map", { body: { keys, jobId } }));

/** Seconds in a .NET TimeSpan as JSON ("1.02:03:04.5" or "02:03:04"); null when absent or unreadable. */
export function timeSpanSeconds(value: string | null | undefined): number | null {
  if (!value) return null;
  const m = /^(?:(\d+)\.)?(\d{1,2}):(\d{2}):(\d{2})(?:\.\d+)?$/.exec(value);
  if (!m) return null;
  return Number(m[1] ?? 0) * 86_400 + Number(m[2]) * 3_600 + Number(m[3]) * 60 + Number(m[4]);
}

/** A rough duration for people: "about 3 days", "about 5 h 20 min", "under a minute". */
export function roughDuration(seconds: number | null, t: TFunction | ((key: string, o?: Record<string, number>) => string)): string {
  const tr = t as (key: string, o?: Record<string, number>) => string;
  if (seconds === null) return "—";
  if (seconds < 60) return tr("backlog.duration.underMinute");
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) return tr("backlog.duration.minutes", { count: minutes });
  const hours = Math.floor(minutes / 60);
  if (hours < 48) return tr("backlog.duration.hours", { hours, minutes: minutes % 60 });
  return tr("backlog.duration.days", { count: Math.round(hours / 24) });
}

/** "accountant post" → "Accountant Post": a cluster label as a job title. */
export const titleCase = (key: string) => key.replace(/(^|\s)(\p{L})/gu, (_, s: string, c: string) => s + c.toLocaleUpperCase());
