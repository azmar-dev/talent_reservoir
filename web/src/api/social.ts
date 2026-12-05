import { queryOptions } from "@tanstack/react-query";
import { api, call, type Schemas } from "./client";

export type SocialOverview = Schemas["SocialOverview"];
export type SocialAccountView = Schemas["SocialAccountView"];
export type JobPostsView = Schemas["JobPostsView"];
export type JobPostView = Schemas["JobPostView"];
export type ChannelStatus = Schemas["ChannelStatus"];
export type Channel = "facebook" | "linkedin";
export const CHANNELS: Channel[] = ["facebook", "linkedin"];

export const socialQuery = () =>
  queryOptions({
    queryKey: ["admin", "social"],
    queryFn: () => call(() => api.GET("/api/admin/social")),
    // Token exchange runs in the Worker (ADR 0003): poll while it works.
    refetchInterval: (q) => (q.state.data?.channels.some((c) => c.connectState === "Exchanging") ? 2000 : 60_000),
  });

export const jobPostsQuery = (jobId: string) =>
  queryOptions({
    queryKey: ["jobs", "posts", jobId],
    queryFn: () => call(() => api.GET("/api/jobs/{jobId}/posts", { params: { path: { jobId } } })),
    // Text, card and publishing happen in the Worker: poll while any of them is under way.
    refetchInterval: (q) => (q.state.data?.posts.some(busy) ? 2000 : false),
  });

export function busy(p: JobPostView): boolean {
  return p.textStatus === "Pending" || p.imageStatus === "Pending" || p.status === "Publishing";
}

export function capabilityVariant(c: SocialAccountView["capability"]): "healthy" | "degraded" | "neutral" {
  return c === "Api" ? "healthy" : c === "ManualOnly" ? "degraded" : "neutral";
}

export function postStatusVariant(s: JobPostView["status"]): "healthy" | "degraded" | "unhealthy" | "neutral" {
  return s === "Published" ? "healthy" : s === "Failed" ? "unhealthy" : s === "Draft" ? "neutral" : "degraded";
}

/** Right-to-left post languages: Arabic and Kurdish (Sorani). */
export function isRtl(language: string): boolean {
  return language === "ar" || language === "ckb";
}

/** The page address a manual post is made on, if the channel's page address is known. */
export function channelHome(channel: Channel, pageUrl: string | null | undefined): string {
  return pageUrl ?? (channel === "facebook" ? "https://www.facebook.com/" : "https://www.linkedin.com/");
}
