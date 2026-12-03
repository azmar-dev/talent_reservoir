import { queryOptions, useQuery, type QueryClient } from "@tanstack/react-query";
import { api, ApiError, call, resetAntiforgery, type Schemas } from "./client";

export type Me = Schemas["MeResponse"];

/** The signed-in user, or null when signed out. */
export const meQuery = queryOptions({
  queryKey: ["me"],
  queryFn: async (): Promise<Me | null> => {
    try {
      return await call(() => api.GET("/api/auth/me"));
    } catch (e) {
      if (e instanceof ApiError && e.status === 401) return null;
      throw e;
    }
  },
  staleTime: 60_000,
});

export function useMe() {
  return useQuery(meQuery);
}

/** After any sign-in state change: new antiforgery token, fresh user, no cached data from the old user. */
export async function onAuthChanged(queryClient: QueryClient) {
  resetAntiforgery();
  queryClient.removeQueries({ predicate: (q) => q.queryKey[0] !== "me" });
  await queryClient.invalidateQueries({ queryKey: ["me"] });
}

/** Reads key=value pairs from the URL fragment (single-use tokens never travel to the server in URLs). */
export function readFragment(hash: string = window.location.hash): Record<string, string> {
  const out: Record<string, string> = {};
  for (const part of hash.replace(/^#/, "").split("&")) {
    const i = part.indexOf("=");
    if (i > 0) out[part.slice(0, i)] = decodeURIComponent(part.slice(i + 1));
  }
  return out;
}

/** Removes the fragment from the address bar so the token is not left in history or screenshots. */
export function clearFragment() {
  if (window.location.hash) window.history.replaceState(null, "", window.location.pathname + window.location.search);
}
