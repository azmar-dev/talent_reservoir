import { useInfiniteQuery } from "@tanstack/react-query";
import { createFileRoute, useNavigate } from "@tanstack/react-router";
import { useId, useState } from "react";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { useMe } from "@/api/auth";
import { api, call } from "@/api/client";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import { HelpButton } from "@/help/help-button";
import { Input } from "@/components/ui/input";
import { Table, Td, Th } from "@/components/ui/table";
import { formatDateTime } from "@/lib/forms";

export const Route = createFileRoute("/_app/admin/audit")({
  validateSearch: z.object({ action: z.string().optional() }), // filters live in the URL (doc 08)
  component: AuditPage,
});

function AuditPage() {
  const { t } = useTranslation();
  const filterId = useId(); // the label points at the input: nested, it would name the help button first
  const { data: me } = useMe();
  const navigate = useNavigate({ from: Route.fullPath });
  const { action } = Route.useSearch();
  const [draft, setDraft] = useState(action ?? "");
  const audit = useInfiniteQuery({
    queryKey: ["admin", "audit", action ?? ""],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) =>
      call(() => api.GET("/api/admin/audit", { params: { query: { action: action || undefined, before: pageParam, limit: 100 } } })),
    getNextPageParam: (last) => last.nextBefore ?? undefined,
  });
  const rows = audit.data?.pages.flatMap((p) => p.items) ?? [];
  const exportHref = `/api/admin/audit/export${action ? `?action=${encodeURIComponent(action)}` : ""}`;

  return (
    <div className="flex flex-col gap-6">
      <h1 className="text-2xl font-semibold">{t("admin.audit.title")}</h1>
      <form
        data-help-scope
        className="flex flex-wrap items-end gap-2"
        onSubmit={(e) => {
          e.preventDefault();
          void navigate({ search: { action: draft.trim() || undefined } });
        }}
      >
        <label className="flex flex-col gap-1 text-sm" htmlFor={filterId}>
          <span className="flex items-center gap-1">
            {t("admin.audit.actionFilter")} <HelpButton topic="audit.filter" label={t("admin.audit.actionFilter")} />
          </span>
          <Input id={filterId} value={draft} onChange={(e) => setDraft(e.target.value)} placeholder="auth.login" className="w-64" />
        </label>
        <Button type="submit" variant="outline">
          {t("common.continue")}
        </Button>
        <Button asChild variant="outline">
          <a href={exportHref} download>
            {t("admin.audit.export")}
          </a>
        </Button>
      </form>
      {audit.isError && <Alert>{audit.error.message}</Alert>}
      <Card>
        <CardContent className="pt-5">
          <div className="mb-2 flex items-center gap-1 text-sm text-muted-foreground">
            <HelpButton topic="audit.columns" label={t("admin.audit.columnsHelp")} /> {t("admin.audit.columnsHelp")}
          </div>
          <Table>
            <thead>
              <tr>
                <Th>{t("admin.audit.at")}</Th>
                <Th>{t("admin.audit.action")}</Th>
                <Th>{t("admin.audit.user")}</Th>
                <Th>{t("admin.audit.entity")}</Th>
                <Th>{t("admin.audit.ip")}</Th>
                <Th>{t("admin.audit.details")}</Th>
              </tr>
            </thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.id}>
                  <Td className="whitespace-nowrap">{formatDateTime(r.at, me?.timeZone)}</Td>
                  <Td className="font-mono text-xs">{r.action}</Td>
                  <Td className="font-mono text-xs">{r.userId?.slice(0, 8) ?? "—"}</Td>
                  <Td className="font-mono text-xs">{r.entityType ? `${r.entityType}:${r.entityId?.slice(0, 8) ?? ""}` : "—"}</Td>
                  <Td className="font-mono text-xs">{r.ip ?? "—"}</Td>
                  <Td className="max-w-xs truncate font-mono text-xs" title={r.details ?? ""}>
                    {r.details ?? ""}
                  </Td>
                </tr>
              ))}
            </tbody>
          </Table>
          {rows.length === 0 && !audit.isPending && <p className="py-4 text-sm text-muted-foreground">{t("admin.audit.empty")}</p>}
          {audit.hasNextPage && (
            <Button variant="outline" className="mt-4" onClick={() => void audit.fetchNextPage()} disabled={audit.isFetchingNextPage}>
              {t("common.loadMore")}
            </Button>
          )}
        </CardContent>
      </Card>
    </div>
  );
}
