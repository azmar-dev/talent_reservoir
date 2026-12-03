import { QueryClient, QueryObserver } from "@tanstack/react-query";
import { describe, expect, it } from "vitest";
import { onAuthChanged } from "./auth";

describe("onAuthChanged", () => {
  it("drops the old user's data but refetches the branding for the new user", async () => {
    const client = new QueryClient();
    let brandingFetches = 0;
    const branding = new QueryObserver(client, { queryKey: ["branding"], queryFn: () => ++brandingFetches, staleTime: Infinity });
    const unsubscribe = branding.subscribe(() => {});
    client.setQueryData(["jobs", "list"], ["secret"]);
    await vi.waitFor(() => expect(client.getQueryData(["branding"])).toBe(1)); // settled, not just started

    await onAuthChanged(client);

    expect(brandingFetches).toBe(2);
    expect(client.getQueryData(["jobs", "list"])).toBeUndefined();
    unsubscribe();
  });
});
