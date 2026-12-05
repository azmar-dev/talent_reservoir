import { useMutation, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link, useNavigate } from "@tanstack/react-router";
import { useState } from "react";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { onAuthChanged } from "@/api/auth";
import { api, ApiError, call } from "@/api/client";
import { Field } from "@/components/field";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { safeRedirect } from "@/lib/redirect";

export const Route = createFileRoute("/_public/login/2fa")({
  validateSearch: z.object({ redirect: z.string().optional() }),
  component: SecondFactorPage,
});

function SecondFactorPage() {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const { redirect } = Route.useSearch();
  const [useRecovery, setUseRecovery] = useState(false);
  const [value, setValue] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [expired, setExpired] = useState(false);

  const verify = useMutation({
    mutationFn: () =>
      call(() => api.POST("/api/auth/login/2fa", { body: useRecovery ? { code: null, recoveryCode: value.trim() } : { code: value.replace(/\s/g, ""), recoveryCode: null } })),
    onSuccess: async () => {
      await onAuthChanged(queryClient);
      await navigate({ href: safeRedirect(redirect) });
    },
    onError: (e) => {
      if (e instanceof ApiError && e.code === "two_factor_expired") setExpired(true);
      setError(e.message);
      setValue("");
    },
  });

  if (expired)
    return (
      <div className="flex flex-col gap-4">
        <Alert>{t("auth.twoFactor.expired")}</Alert>
        <Button asChild>
          <Link to="/login">{t("auth.login.title")}</Link>
        </Button>
      </div>
    );

  return (
    <form
      className="flex flex-col gap-4"
      onSubmit={(e) => {
        e.preventDefault();
        setError(null);
        verify.mutate();
      }}
    >
      <h1 className="text-xl font-semibold">{t("auth.twoFactor.title")}</h1>
      <p className="text-sm text-muted-foreground">{t("auth.twoFactor.intro")}</p>
      {error && <Alert>{error}</Alert>}
      <Field help="account.code" label={useRecovery ? t("common.recoveryCode") : t("common.code")}>
        <Input
          value={value}
          onChange={(e) => setValue(e.target.value)}
          inputMode={useRecovery ? "text" : "numeric"}
          autoComplete="one-time-code"
          autoFocus
          maxLength={useRecovery ? 32 : 7}
          required
        />
      </Field>
      <Button type="submit" disabled={verify.isPending || value.trim().length === 0}>
        {t("auth.twoFactor.submit")}
      </Button>
      <Button
        variant="link"
        onClick={() => {
          setUseRecovery(!useRecovery);
          setValue("");
        }}
      >
        {useRecovery ? t("auth.twoFactor.useCode") : t("auth.twoFactor.useRecovery")}
      </Button>
    </form>
  );
}
