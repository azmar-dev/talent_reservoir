import { useQuery } from "@tanstack/react-query";
import { createFileRoute, Link, useNavigate } from "@tanstack/react-router";
import { Search } from "lucide-react";
import { useState } from "react";
import { useTranslation } from "react-i18next";
import { useMe } from "@/api/auth";
import { dashboardQuery } from "@/api/candidates";
import { ShortDate } from "@/components/candidate-bits";
import { StatusPanel } from "@/components/status-panel";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { HelpButton } from "@/help/help-button";
import { Input } from "@/components/ui/input";
import { Table, Td, Th } from "@/components/ui/table";

/** Doc 08 dashboard: new CVs, unassigned count, pipeline health, open jobs with counts. */
export const Route = createFileRoute("/_app/")({ component: HomePage });

function HomePage() {
  const { t } = useTranslation();
  const { data: me } = useMe();
  const dashboard = useQuery(dashboardQuery());
  const navigate = useNavigate();
  const [q, setQ] = useState("");
  if (!me) return null;
  const d = dashboard.data;

  return (
    <div className="flex flex-col gap-6">
      <div className="flex flex-wrap items-end justify-between gap-4">
        <div>
          <h1 className="text-2xl font-semibold">{t("home.welcome", { name: me.displayName })}</h1>
          <p className="mt-1 text-sm text-muted-foreground">{me.role === "HiringManager" ? t("home.introManager") : t("home.intro")}</p>
        </div>
        <form
          className="relative flex w-full max-w-sm items-center gap-1"
          role="search"
          onSubmit={(e) => {
            e.preventDefault();
            void navigate({ to: "/candidates", search: q.trim() ? { q: q.trim() } : {} });
          }}
        >
          <Search className="pointer-events-none absolute start-3 top-1/2 size-4 -translate-y-1/2 text-muted-foreground" aria-hidden />
          <Input className="ps-9" value={q} onChange={(e) => setQ(e.target.value)} placeholder={t("home.searchPlaceholder")} aria-label={t("search.label")} />
          <HelpButton topic="candidates.search" label={t("search.label")} />
        </form>
      </div>
      {dashboard.isError && <Alert>{t("common.error")}</Alert>}
      <div className="-mb-3 flex items-center gap-1 text-sm text-muted-foreground">
        <HelpButton topic="dashboard.counts" label={t("home.countsHelp")} /> {t("home.countsHelp")}
      </div>
      <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-4" data-testid="dashboard-stats">
        <Stat label={t("home.receivedToday")} value={d?.receivedToday} />
        <Stat label={t("home.receivedWeek")} value={d?.receivedWeek} />
        {d?.unassigned !== null && d?.unassigned !== undefined && (
          <Stat label={t("home.unassigned")} value={d.unassigned} to={Number(d.unassigned) > 0 ? "/inbox/unassigned" : undefined} warn={Number(d.unassigned) > 0} />
        )}
        {d?.candidates !== null && d?.candidates !== undefined && <Stat label={t("home.candidates")} value={d.candidates} to="/candidates" />}
        {d?.pipeline && (
          <Stat
            label={t("home.pipeline")}
            value={Number(d.pipeline.failed) > 0 ? t("home.failed", { count: Number(d.pipeline.failed) }) : t("home.pending", { count: Number(d.pipeline.pending) })}
            to="/admin/pipeline"
            warn={Number(d.pipeline.failed) > 0}
          />
        )}
      </div>
      <Card>
        <CardHeader>
          <CardTitle className="flex items-center gap-1">
            {t("home.openJobs")} <HelpButton topic="dashboard.openJobs" label={t("home.openJobs")} />
          </CardTitle>
        </CardHeader>
        <CardContent>
          {d && d.openJobs.length === 0 ? (
            <p className="text-sm text-muted-foreground">{t("home.noOpenJobs")}</p>
          ) : (
            <Table>
              <thead>
                <tr>
                  <Th>{t("jobs.columns.title")}</Th>
                  <Th className="text-end">{t("home.applicants")}</Th>
                  <Th className="text-end">{t("home.new")}</Th>
                  <Th className="text-end">{t("home.suggestions")}</Th>
                  <Th>{t("jobs.columns.closes")}</Th>
                </tr>
              </thead>
              <tbody>
                {d?.openJobs.map((j) => (
                  <tr key={j.id}>
                    <Td>
                      <Link to="/jobs/$jobId" params={{ jobId: j.id }} search={{ tab: "applicants" }} className="font-medium hover:underline">
                        {j.title}
                      </Link>{" "}
                      <span className="font-mono text-xs text-muted-foreground">{j.code}</span>
                    </Td>
                    <Td className="text-end tabular-nums">{String(j.applicants)}</Td>
                    <Td className="text-end tabular-nums">{Number(j.new) > 0 ? <Badge variant="degraded">{String(j.new)}</Badge> : "0"}</Td>
                    <Td className="text-end tabular-nums">{String(j.suggestions)}</Td>
                    <Td>
                      <ShortDate iso={j.closesAt} />
                    </Td>
                  </tr>
                ))}
              </tbody>
            </Table>
          )}
        </CardContent>
      </Card>
      {me.role === "Admin" && <StatusPanel />}
    </div>
  );
}

function Stat({ label, value, to, warn }: { label: string; value?: number | string | null; to?: "/inbox/unassigned" | "/candidates" | "/admin/pipeline"; warn?: boolean }) {
  const body = (
    <Card className={warn ? "border-warning" : undefined}>
      <CardContent className="flex flex-col gap-1 p-4">
        <span className="text-sm text-muted-foreground">{label}</span>
        <span className="text-2xl font-semibold tabular-nums">{value === undefined || value === null ? "—" : String(value)}</span>
      </CardContent>
    </Card>
  );
  return to ? (
    <Link to={to} className="rounded-lg focus-visible:outline-2 focus-visible:outline-primary">
      {body}
    </Link>
  ) : (
    body
  );
}
