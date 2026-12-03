import { useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, redirect, useNavigate } from "@tanstack/react-router";
import { useState } from "react";
import { useTranslation } from "react-i18next";
import { meQuery, onAuthChanged } from "@/api/auth";
import { api, call } from "@/api/client";
import { AuthenticatorSetup, RecoveryCodes } from "@/components/authenticator-setup";
import { Alert } from "@/components/ui/alert";

export const Route = createFileRoute("/_public/setup-2fa")({
  beforeLoad: async ({ context }) => {
    const me = await context.queryClient.fetchQuery(meQuery);
    if (!me) throw redirect({ to: "/login" });
    if (me.mfaEnrolled) throw redirect({ to: "/" });
    return { me };
  },
  component: SetupPage,
});

function SetupPage() {
  const { t } = useTranslation();
  const { me } = Route.useRouteContext();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const [codes, setCodes] = useState<string[] | null>(null);
  // POST, but idempotent from the user's point of view: each call issues a fresh pending key.
  const setup = useQuery({
    queryKey: ["enrol", me.id],
    queryFn: () => call(() => api.POST("/api/auth/enrol/start")),
    staleTime: Infinity,
    gcTime: 0,
    retry: false,
  });

  if (codes)
    return (
      <RecoveryCodes
        codes={codes}
        email={me.email}
        onDone={async () => {
          await onAuthChanged(queryClient);
          await navigate({ to: "/" });
        }}
      />
    );

  return (
    <div className="flex flex-col gap-4">
      <h1 className="text-xl font-semibold">{t("auth.setup.title")}</h1>
      <p className="text-sm text-muted-foreground">{t("auth.setup.intro")}</p>
      {setup.isError && <Alert>{setup.error.message}</Alert>}
      {setup.isPending && <p className="text-sm text-muted-foreground">{t("common.loading")}</p>}
      {setup.data && (
        <AuthenticatorSetup
          setup={setup.data}
          confirm={(code) => call(() => api.POST("/api/auth/enrol/confirm", { body: { code } }))}
          onConfirmed={setCodes}
        />
      )}
    </div>
  );
}
