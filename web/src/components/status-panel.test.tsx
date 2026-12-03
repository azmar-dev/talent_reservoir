import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { HealthReport } from "@/api/health";
import { StatusPanel } from "./status-panel";

function renderPanel() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={client}>
      <StatusPanel refetchIntervalMs={0} />
    </QueryClientProvider>,
  );
}

function mockFetch(health: { status: number; body?: unknown }) {
  vi.stubGlobal(
    "fetch",
    vi.fn(async (url: string) => {
      if (url === "/health/ready") return new Response(JSON.stringify(health.body), { status: health.status });
      return new Response(JSON.stringify({ product: "x", version: "0.1.0", environment: "Development" }), { status: 200 });
    }),
  );
}

const report: HealthReport = {
  status: "Unhealthy",
  totalDurationMs: 12,
  checkedAt: new Date().toISOString(),
  dependencies: [
    { name: "postgres", status: "Healthy", description: "Connected; schema up to date.", durationMs: 3 },
    { name: "clamd", status: "Unhealthy", description: "Unreachable.", durationMs: 5 },
    { name: "llm", status: "Degraded", description: "No LLM provider configured yet (Phase 6).", durationMs: 0 },
  ],
};

describe("StatusPanel", () => {
  afterEach(() => vi.unstubAllGlobals());

  it("lists every dependency with its state, also when the API answers 503", async () => {
    mockFetch({ status: 503, body: report });
    renderPanel();
    expect(await screen.findByText("PostgreSQL (database)")).toBeInTheDocument();
    expect(screen.getByText("ClamAV (virus scanner)")).toBeInTheDocument();
    expect(screen.getByText("Unreachable.")).toBeInTheDocument();
    expect(screen.getAllByText("Unhealthy").length).toBeGreaterThanOrEqual(2); // overall + clamd
    expect(screen.getByText("Degraded")).toBeInTheDocument();
    expect(await screen.findByText(/Version 0\.1\.0/)).toBeInTheDocument();
  });

  it("shows an alert when the API cannot be reached", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => Promise.reject(new TypeError("network"))));
    renderPanel();
    expect(await screen.findByRole("alert")).toHaveTextContent("The API is not reachable.");
  });
});
