import { queryOptions } from "@tanstack/react-query";
import { api, call, type Schemas } from "./client";

export type CompanyOption = Schemas["CompanyOption"];
export type CompanyView = Schemas["CompanyView"];

/** The group's companies (ADR 0026): names and Job ID prefixes, for every signed-in user. */
export const companiesQuery = queryOptions({
  queryKey: ["companies"],
  queryFn: () => call(() => api.GET("/api/companies")),
  staleTime: 60_000,
});
