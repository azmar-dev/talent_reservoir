import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { SourceNotice } from "./source-notice";

describe("SourceNotice", () => {
  afterEach(() => vi.restoreAllMocks());

  it("names the license and links to this deployment's source (AGPL-3.0 §13)", async () => {
    vi.spyOn(globalThis, "fetch").mockResolvedValue(
      new Response(JSON.stringify({ product: "x", version: "1", environment: "Test", license: "AGPL-3.0-or-later", sourceUrl: "https://source.example.test/repo" }), {
        status: 200,
        headers: { "Content-Type": "application/json" },
      }),
    );
    render(
      <QueryClientProvider client={new QueryClient()}>
        <SourceNotice />
      </QueryClientProvider>,
    );
    expect(await screen.findByRole("link", { name: "Source code" })).toHaveAttribute("href", "https://source.example.test/repo");
    expect(screen.getByRole("link", { name: "GNU AGPL-3.0" })).toHaveAttribute("href", "https://www.gnu.org/licenses/agpl-3.0.html");
    expect(screen.getByTestId("source-notice")).toHaveTextContent(/free software.*no warranty/i);
  });
});
