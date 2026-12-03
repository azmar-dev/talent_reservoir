import { queryOptions, useQuery } from "@tanstack/react-query";
import { api, call, type Schemas } from "./client";

export type Branding = Schemas["BrandingResponse"];

/** Public: the sign-in page is branded too. Refetched after sign-in and after an admin saves changes. */
export const brandingQuery = queryOptions({
  queryKey: ["branding"],
  queryFn: () => call(() => api.GET("/api/branding")),
  staleTime: 5 * 60_000,
});

export const useBranding = () => useQuery(brandingQuery);
