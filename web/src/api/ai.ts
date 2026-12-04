import { queryOptions } from "@tanstack/react-query";
import { api, call, type Schemas } from "./client";

export type AiOverview = Schemas["AiOverview"];
export type AiProvider = Schemas["ProviderView"];
export type AiRoute = Schemas["RouteView"];
export type SpendRow = Schemas["SpendRow"];
export type AiProviderKind = Exclude<Schemas["LlmProviderKind"], null>;
export type AiDataPolicy = Exclude<Schemas["LlmProviderDataPolicy"], null>;

export const AI_PROVIDER_KINDS: AiProviderKind[] = ["Gemini", "OpenAiCompatible"];
export const AI_DATA_POLICIES: AiDataPolicy[] = ["TrainingAllowed", "NoTraining"];

/** Suggested base URLs; the admin can change them (any OpenAI-compatible endpoint works). */
export const DEFAULT_BASE_URL: Record<AiProviderKind, string> = {
  Gemini: "https://generativelanguage.googleapis.com",
  OpenAiCompatible: "https://api.openai.com/v1",
};

export const aiOverviewQuery = () =>
  queryOptions({
    queryKey: ["admin", "ai"],
    queryFn: () => call(() => api.GET("/api/admin/ai")),
    // A provider test runs in the Worker: poll until it has an answer (ADR 0003).
    refetchInterval: (q) => (q.state.data?.providers.some((p) => p.testStatus === "Requested") ? 2000 : 60_000),
  });

export function formatUsd(value: number | string | null | undefined): string {
  const n = Number(value ?? 0);
  return new Intl.NumberFormat(undefined, { style: "currency", currency: "USD", minimumFractionDigits: 2, maximumFractionDigits: n !== 0 && Math.abs(n) < 1 ? 4 : 2 }).format(n);
}

/** Share of the monthly budget spent, 0–100, or null without a budget. */
export function budgetUsed(spent: number | string, budget: number | string | null | undefined): number | null {
  if (budget === null || budget === undefined) return null;
  const b = Number(budget);
  if (b <= 0) return 100;
  return Math.min(100, Math.round((Number(spent) / b) * 100));
}

/** Routes for the PUT: purposes without a provider are left out. */
export function routesBody(choice: Record<string, { providerId: string; fallbackProviderId: string }>): AiRoute[] {
  return Object.entries(choice)
    .filter(([, c]) => c.providerId)
    .map(([purpose, c]) => ({
      purpose,
      providerId: c.providerId,
      fallbackProviderId: c.fallbackProviderId && c.fallbackProviderId !== c.providerId ? c.fallbackProviderId : null,
    }));
}

export function testVariant(status: AiProvider["testStatus"]): "healthy" | "degraded" | "unhealthy" | "neutral" {
  return status === "Succeeded" ? "healthy" : status === "Failed" ? "unhealthy" : status === "Requested" ? "degraded" : "neutral";
}
