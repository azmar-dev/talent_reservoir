import { useQuery } from "@tanstack/react-query";
import { CircleAlert, CircleCheck, CircleDashed, TriangleAlert } from "lucide-react";
import { useTranslation } from "react-i18next";
import { fetchHealth, fetchSystemInfo, type HealthState } from "@/api/health";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { HelpButton } from "@/help/help-button";

const variant = { Healthy: "healthy", Degraded: "degraded", Unhealthy: "unhealthy" } as const;
const Icon = { Healthy: CircleCheck, Degraded: TriangleAlert, Unhealthy: CircleAlert } as const;

function StateBadge({ state }: { state: HealthState }) {
  const { t } = useTranslation();
  const I = Icon[state] ?? CircleDashed;
  return (
    <Badge variant={variant[state] ?? "neutral"}>
      <I aria-hidden className="size-3.5" />
      {t(`status.states.${state}`)}
    </Badge>
  );
}

export function StatusPanel({ refetchIntervalMs = 5000 }: { refetchIntervalMs?: number }) {
  const { t } = useTranslation();
  const health = useQuery({
    queryKey: ["health"],
    queryFn: ({ signal }) => fetchHealth(signal),
    refetchInterval: refetchIntervalMs,
    retry: false,
  });
  const info = useQuery({ queryKey: ["system-info"], queryFn: ({ signal }) => fetchSystemInfo(signal), retry: false });

  return (
    <Card>
      <CardHeader>
        <div className="flex items-center justify-between gap-4">
          <CardTitle className="flex items-center gap-1">
            {t("status.title")} <HelpButton topic="dashboard.status" label={t("status.title")} />
          </CardTitle>
          {health.data && (
            <span className="flex items-center gap-2 text-sm">
              {t("status.overall")} <StateBadge state={health.data.status} />
            </span>
          )}
        </div>
        <p className="text-sm text-muted-foreground">{t("status.subtitle")}</p>
      </CardHeader>
      <CardContent>
        {health.isPending && <p className="text-sm text-muted-foreground">{t("status.loading")}</p>}
        {health.isError && (
          <p role="alert" className="text-sm text-danger">
            {t("status.unreachable")}
          </p>
        )}
        {health.data && (
          <table className="w-full text-sm">
            <thead className="text-start text-muted-foreground">
              <tr className="border-b border-border">
                <th className="py-2 pe-4 text-start font-medium">{t("status.dependency")}</th>
                <th className="py-2 pe-4 text-start font-medium">{t("status.state")}</th>
                <th className="py-2 pe-4 text-start font-medium">{t("status.details")}</th>
                <th className="py-2 text-end font-medium">{t("status.duration")}</th>
              </tr>
            </thead>
            <tbody>
              {(health.data.dependencies ?? []).map((d) => (
                <tr key={d.name} className="border-b border-border last:border-0">
                  <td className="py-2 pe-4">{t(`status.names.${d.name}`, { defaultValue: d.name })}</td>
                  <td className="py-2 pe-4">
                    <StateBadge state={d.status} />
                  </td>
                  <td className="py-2 pe-4 text-muted-foreground">{d.description}</td>
                  <td className="py-2 text-end tabular-nums text-muted-foreground">{d.durationMs} ms</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
        <div className="mt-4 flex flex-wrap justify-between gap-2 text-xs text-muted-foreground">
          {health.data && <span>{t("status.lastChecked", { time: new Date(health.data.checkedAt).toLocaleTimeString() })}</span>}
          {info.data && <span>{t("status.version", { version: info.data.version, environment: info.data.environment })}</span>}
        </div>
      </CardContent>
    </Card>
  );
}
