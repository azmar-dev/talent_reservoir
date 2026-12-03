import { useMutation, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link } from "@tanstack/react-router";
import { useTranslation } from "react-i18next";
import { onAuthChanged } from "@/api/auth";
import { api, call } from "@/api/client";
import { useLinkParams } from "@/components/link-token";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";

export const Route = createFileRoute("/_public/confirm-email")({ component: ConfirmEmailPage });

/** A button, not an automatic call on load: link scanners and prefetchers must not confirm changes. */
function ConfirmEmailPage() {
  const { t } = useTranslation();
  const { uid, email, token } = useLinkParams();
  const queryClient = useQueryClient();
  const confirm = useMutation({
    mutationFn: () => call(() => api.POST("/api/auth/email/confirm", { body: { userId: uid!, newEmail: email!, token: token! } })),
    onSuccess: () => onAuthChanged(queryClient),
  });

  if (!uid || !email || !token) return <Alert>{t("auth.confirmEmail.missing")}</Alert>;
  return (
    <div className="flex flex-col gap-4">
      <h1 className="text-xl font-semibold">{t("auth.confirmEmail.title")}</h1>
      {confirm.isSuccess ? (
        <>
          <Alert variant="success">{t("auth.confirmEmail.done", { email })}</Alert>
          <Button asChild>
            <Link to="/">{t("common.continue")}</Link>
          </Button>
        </>
      ) : (
        <>
          <p className="text-sm">{t("auth.confirmEmail.intro", { email })}</p>
          {confirm.isError && <Alert>{confirm.error.message}</Alert>}
          <Button onClick={() => confirm.mutate()} disabled={confirm.isPending}>
            {t("auth.confirmEmail.submit")}
          </Button>
        </>
      )}
    </div>
  );
}
