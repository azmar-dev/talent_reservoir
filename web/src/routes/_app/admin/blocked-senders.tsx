import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { useState } from "react";
import { useTranslation } from "react-i18next";
import { api, call } from "@/api/client";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Table, Td, Th } from "@/components/ui/table";
import { HelpButton } from "@/help/help-button";
import { formatDateTime } from "@/lib/forms";

/**
 * Admin → Blocked senders (ADR 0028): addresses whose emails Talent Reservoir skips, set when candidates were erased
 * for a security risk. Each shows the email that caused it; unblocking lets new emails in again. The mailbox itself
 * is never changed.
 */
export const Route = createFileRoute("/_app/admin/blocked-senders")({ component: BlockedSendersPage });

const blockedQuery = () => ({
  queryKey: ["admin", "blocked-senders"],
  queryFn: () => call(() => api.GET("/api/admin/blocked-senders")),
});

function BlockedSendersPage() {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const list = useQuery(blockedQuery());
  const [confirming, setConfirming] = useState<string | null>(null);
  const unblock = useMutation({
    mutationFn: (id: string) => call(() => api.DELETE("/api/admin/blocked-senders/{id}", { params: { path: { id } } })),
    onSuccess: () => {
      setConfirming(null);
      void queryClient.invalidateQueries({ queryKey: ["admin", "blocked-senders"] });
    },
  });
  const rows = list.data ?? [];
  return (
    <div className="flex flex-col gap-6">
      <div>
        <h1 className="flex items-center gap-1 text-2xl font-semibold">
          {t("admin.blocked.title")} <HelpButton topic="blocked.list" label={t("admin.blocked.title")} />
        </h1>
        <p className="text-sm text-muted-foreground">{t("admin.blocked.intro")}</p>
      </div>
      {list.isError && <Alert>{list.error.message}</Alert>}
      {unblock.isError && <Alert>{unblock.error.message}</Alert>}
      {list.isSuccess && rows.length === 0 && (
        <p className="rounded-md border border-dashed border-border p-6 text-center text-sm text-muted-foreground">{t("admin.blocked.empty")}</p>
      )}
      {rows.length > 0 && (
        <Table data-testid="blocked-senders">
          <thead>
            <tr>
              <Th>{t("admin.blocked.sender")}</Th>
              <Th>{t("admin.blocked.cause")}</Th>
              <Th>{t("admin.blocked.blocked")}</Th>
              <Th>{t("admin.blocked.lastSkipped")}</Th>
              <Th />
            </tr>
          </thead>
          <tbody>
            {rows.map((b) => (
              <tr key={b.id} data-testid="blocked-sender">
                <Td className="break-all font-mono text-sm">{b.address}</Td>
                <Td className="max-w-md">
                  <div className="text-sm">{b.causeSubject || t("admin.blocked.noSubject")}</div>
                  <div className="text-xs text-muted-foreground">
                    {b.causeReceivedAt && t("admin.blocked.received", { at: formatDateTime(b.causeReceivedAt) })}
                    {b.causeCandidateCode && ` · ${t("admin.blocked.erased", { code: b.causeCandidateCode })}`}
                  </div>
                  {b.causeFiles.length > 0 && <div className="break-words text-xs text-muted-foreground">{b.causeFiles.join(", ")}</div>}
                </Td>
                <Td className="text-sm">
                  {formatDateTime(b.blockedAt)}
                  {b.blockedByName && <div className="text-xs text-muted-foreground">{b.blockedByName}</div>}
                </Td>
                <Td className="text-sm">{b.lastSkippedAt ? formatDateTime(b.lastSkippedAt) : t("admin.blocked.never")}</Td>
                <Td className="text-right">
                  {confirming === b.id ? (
                    <div className="flex justify-end gap-1">
                      <Button size="sm" disabled={unblock.isPending} onClick={() => unblock.mutate(b.id)} data-testid="unblock-confirm">
                        {t("admin.blocked.confirmUnblock")}
                      </Button>
                      <Button size="sm" variant="ghost" onClick={() => setConfirming(null)}>
                        {t("common.cancel")}
                      </Button>
                    </div>
                  ) : (
                    <Button size="sm" variant="outline" onClick={() => setConfirming(b.id)} data-testid="unblock">
                      {t("admin.blocked.unblock")}
                    </Button>
                  )}
                </Td>
              </tr>
            ))}
          </tbody>
        </Table>
      )}
    </div>
  );
}
