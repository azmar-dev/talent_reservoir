import { queryOptions } from "@tanstack/react-query";
import { api, call, type Schemas } from "./client";

export type MailSource = Schemas["MailSourceView"];
export type MailMessageRow = Schemas["MailMessageRow"];
export type MailSourceMode = Exclude<Schemas["MailSourceMode"], null>;
export type MailSourceTestStatus = Exclude<Schemas["MailSourceTestStatus"], null>;

export const MAIL_SOURCE_MODES: MailSourceMode[] = ["Both", "Live", "Backfill"];

export const mailSourcesQuery = () =>
  queryOptions({
    queryKey: ["admin", "mail-sources"],
    queryFn: () => call(() => api.GET("/api/admin/mail-sources")),
    // A connection test runs in the Worker: poll until it has an answer (ADR 0003).
    refetchInterval: (q) => (q.state.data?.some((s) => s.testStatus === "Pending") ? 2000 : 30_000),
  });

export const mailMessagesQuery = (id: string) =>
  queryOptions({
    queryKey: ["admin", "mail-sources", id, "messages"],
    queryFn: () => call(() => api.GET("/api/admin/mail-sources/{id}/messages", { params: { path: { id }, query: { limit: 50 } } })),
    refetchInterval: 30_000,
  });

export function testVariant(status: MailSourceTestStatus): "healthy" | "degraded" | "unhealthy" | "neutral" {
  return status === "Succeeded" ? "healthy" : status === "Failed" ? "unhealthy" : status === "Pending" ? "degraded" : "neutral";
}

/** The health of a running source: failing (with an error), waiting for its first sync, or fine. */
export function syncState(s: Pick<MailSource, "enabled" | "lastError" | "lastSuccessAt">): "off" | "error" | "waiting" | "ok" {
  if (!s.enabled) return "off";
  if (s.lastError) return "error";
  return s.lastSuccessAt ? "ok" : "waiting";
}

/** Reads a file as base64 (no data: prefix) for the certificate upload. */
export async function fileToBase64(file: Blob): Promise<string> {
  const bytes = new Uint8Array(await file.arrayBuffer());
  let binary = "";
  for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(binary);
}
