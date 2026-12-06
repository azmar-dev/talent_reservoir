import { useQuery } from "@tanstack/react-query";
import { createFileRoute, Link } from "@tanstack/react-router";
import { Plus } from "lucide-react";
import { useDeferredValue, useState } from "react";
import { useTranslation } from "react-i18next";
import { useMe } from "@/api/auth";
import { companiesQuery } from "@/api/companies";
import { dateOnly, JOB_STATUSES, jobsQuery, statusVariant, type JobSort, type JobStatus } from "@/api/jobs";
import { SortableTh } from "@/components/ui/sortable-th";
import { nextSort, type SortState } from "@/lib/sort";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import { Input, Select } from "@/components/ui/input";
import { HelpButton } from "@/help/help-button";
import { Table, Td, Th } from "@/components/ui/table";
import { cn } from "@/lib/utils";

export const Route = createFileRoute("/_app/jobs/")({ component: JobsPage });

function JobsPage() {
  const { t } = useTranslation();
  const { data: me } = useMe();
  const [status, setStatus] = useState<JobStatus | undefined>(undefined);
  const [search, setSearch] = useState("");
  const q = useDeferredValue(search.trim());
  const [sort, setSort] = useState<SortState<JobSort>>({ by: "Code", dir: "desc" });
  const [company, setCompany] = useState("");
  const companies = useQuery(companiesQuery).data ?? [];
  const jobs = useQuery(jobsQuery(status, q, sort, company));
  // Text columns start A→Z; the Job ID and dates start newest first; a second click reverses.
  const onSort = (column: JobSort) => setSort((s) => nextSort(s, column, (c) => (c === "Title" || c === "Department" || c === "Status" ? "asc" : "desc")));
  const header = (column: JobSort, label: string) => <SortableTh column={column} label={label} sort={sort} onSort={onSort} />;
  const staff = me?.role === "Admin" || me?.role === "Recruiter";

  return (
    <div className="flex flex-col gap-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-2xl font-semibold">{t("jobs.title")}</h1>
        {staff && (
          <Button asChild>
            <Link to="/jobs/new">
              <Plus className="size-4" aria-hidden /> {t("jobs.new")}
            </Link>
          </Button>
        )}
      </div>
      <div className="flex flex-wrap items-center gap-3" data-help-scope>
        <HelpButton topic="jobs.status" label={t("jobs.columns.status")} />
        <div role="tablist" aria-label={t("jobs.columns.status")} className="flex flex-wrap gap-1 rounded-md bg-muted p-1">
          {[undefined, ...JOB_STATUSES].map((s) => (
            <button
              key={s ?? "all"}
              role="tab"
              type="button"
              aria-selected={status === s}
              onClick={() => setStatus(s)}
              className={cn("rounded px-3 py-1 text-sm", status === s ? "bg-background font-medium shadow-sm" : "text-muted-foreground hover:text-foreground")}
            >
              {s ? t(`jobs.filter.${s}`) : t("jobs.filter.all")}
            </button>
          ))}
        </div>
        {companies.length > 0 && (
          <Select className="max-w-56" aria-label={t("jobs.columns.company")} value={company} onChange={(e) => setCompany(e.target.value)}>
            <option value="">{t("jobs.allCompanies")}</option>
            <option value="group">{t("jobs.wholeGroup")}</option>
            {companies.map((c) => (
              <option key={c.id} value={c.id}>
                {c.name}
              </option>
            ))}
          </Select>
        )}
        <Input className="max-w-xs" type="search" maxLength={100} placeholder={t("jobs.search")} aria-label={t("jobs.search")} value={search} onChange={(e) => setSearch(e.target.value)} />
      </div>
      <Card>
        <CardContent className="pt-5">
          {jobs.isError && <Alert>{jobs.error.message}</Alert>}
          {jobs.isPending ? (
            <p className="text-sm text-muted-foreground">{t("jobs.loading")}</p>
          ) : jobs.data && jobs.data.length === 0 ? (
            <p className="text-sm text-muted-foreground">{t("jobs.empty")}</p>
          ) : (
            <Table data-testid="jobs-table">
              <thead>
                <tr>
                  {header("Code", t("jobs.columns.code"))}
                  {header("Title", t("jobs.columns.title"))}
                  {companies.length > 0 && <Th>{t("jobs.columns.company")}</Th>}
                  {header("Department", t("jobs.columns.department"))}
                  {header("Status", t("jobs.columns.status"))}
                  {header("Opens", t("jobs.columns.opens"))}
                  {header("Closes", t("jobs.columns.closes"))}
                </tr>
              </thead>
              <tbody>
                {(jobs.data ?? []).map((j) => (
                  <tr key={j.id}>
                    <Td className="font-mono text-xs whitespace-nowrap">{j.code}</Td>
                    <Td>
                      <Link to="/jobs/$jobId" params={{ jobId: j.id }} className="font-medium text-primary hover:underline">
                        {j.title}
                      </Link>
                    </Td>
                    {companies.length > 0 && <Td>{j.companyName ?? t("jobs.wholeGroup")}</Td>}
                    <Td>{j.department ?? t("common.none")}</Td>
                    <Td>
                      <Badge variant={statusVariant(j.status as JobStatus)}>{t(`jobs.status.${j.status}`)}</Badge>
                    </Td>
                    <Td className="whitespace-nowrap">{dateOnly(j.opensAt) || t("common.none")}</Td>
                    <Td className="whitespace-nowrap">{dateOnly(j.closesAt) || t("common.none")}</Td>
                  </tr>
                ))}
              </tbody>
            </Table>
          )}
        </CardContent>
      </Card>
    </div>
  );
}
