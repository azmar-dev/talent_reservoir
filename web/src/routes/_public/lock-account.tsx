import { useMutation, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { useTranslation } from "react-i18next";
import { onAuthChanged } from "@/api/auth";
import { api, call } from "@/api/client";
import { useLinkParams } from "@/components/link-token";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";

export const Route = createFileRoute("/_public/lock-account")({ component: LockAccountPage });

function LockAccountPage() {
  const { t } = useTranslation();
  const { uid, token } = useLinkParams();
  const queryClient = useQueryClient();
  const lock = useMutation({
    mutationFn: () => call(() => api.POST("/api/auth/lock", { body: { userId: uid!, token: token! } })),
    onSuccess: () => onAuthChanged(queryClient),
  });

  if (!uid || !token) return <Alert>{t("auth.lock.missing")}</Alert>;
  return (
    <div className="flex flex-col gap-4">
      <h1 className="text-xl font-semibold">{t("auth.lock.title")}</h1>
      {lock.isSuccess ? (
        <Alert variant="success">{t("auth.lock.done")}</Alert>
      ) : (
        <>
          <p className="text-sm">{t("auth.lock.intro")}</p>
          {lock.isError && <Alert>{lock.error.message}</Alert>}
          <Button variant="danger" onClick={() => lock.mutate()} disabled={lock.isPending}>
            {t("auth.lock.submit")}
          </Button>
        </>
      )}
    </div>
  );
}
