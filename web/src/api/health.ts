export type HealthState = "Healthy" | "Degraded" | "Unhealthy";

export interface DependencyHealth {
  name: string;
  status: HealthState;
  description: string | null;
  durationMs: number;
}

export interface HealthReport {
  status: HealthState;
  totalDurationMs: number;
  checkedAt: string;
  /** Per-dependency details are sent to signed-in administrators only. */
  dependencies?: DependencyHealth[] | null;
}

export interface SystemInfo {
  product: string;
  version: string;
  environment: string;
  /** SPDX id of the product's license (ADR 0023). */
  license: string;
  /** Where this deployment's source is published (AGPL-3.0 §13). */
  sourceUrl: string;
}

/** /health/ready answers 503 with a full report when something is down, so both 200 and 503 carry data. */
export async function fetchHealth(signal?: AbortSignal): Promise<HealthReport> {
  const res = await fetch("/health/ready", { signal, headers: { Accept: "application/json" } });
  if (res.status !== 200 && res.status !== 503) throw new Error(`Unexpected status ${res.status}`);
  return (await res.json()) as HealthReport;
}

export async function fetchSystemInfo(signal?: AbortSignal): Promise<SystemInfo> {
  const res = await fetch("/api/system/info", { signal, headers: { Accept: "application/json" } });
  if (!res.ok) throw new Error(`Unexpected status ${res.status}`);
  return (await res.json()) as SystemInfo;
}
