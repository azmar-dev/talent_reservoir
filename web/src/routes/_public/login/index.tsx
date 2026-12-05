import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link, useNavigate } from "@tanstack/react-router";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { onAuthChanged } from "@/api/auth";
import { signInWithPasskey } from "@/api/passkeys";
import { api, call } from "@/api/client";
import { Field } from "@/components/field";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { HelpButton } from "@/help/help-button";
import { safeRedirect } from "@/lib/redirect";
import { PasskeyCancelled, passkeysSupported } from "@/lib/webauthn";

const search = z.object({ redirect: z.string().optional() });

export const Route = createFileRoute("/_public/login/")({
  validateSearch: search,
  component: LoginPage,
});

function LoginPage() {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const { redirect } = Route.useSearch();
  const [formError, setFormError] = useState<string | null>(null);
  const schema = z.object({ email: z.email(t("validation.email")), password: z.string().min(1, t("validation.required")) });
  const form = useForm<z.infer<typeof schema>>({ resolver: zodResolver(schema), defaultValues: { email: "", password: "" } });

  const login = useMutation({
    mutationFn: (v: z.infer<typeof schema>) => call(() => api.POST("/api/auth/login", { body: v })),
    onSuccess: async (res) => {
      if (res.status === "TwoFactorRequired") {
        await navigate({ to: "/login/2fa", search: { redirect } });
        return;
      }
      await onAuthChanged(queryClient);
      if (res.status === "EnrolmentRequired") await navigate({ to: "/setup-2fa" });
      else await navigate({ href: safeRedirect(redirect) });
    },
    onError: (e) => setFormError(e.message),
  });
  const passkey = useMutation({
    mutationFn: signInWithPasskey,
    onSuccess: async () => {
      await onAuthChanged(queryClient);
      await navigate({ href: safeRedirect(redirect) });
    },
    onError: (e) => {
      if (!(e instanceof PasskeyCancelled)) setFormError(e.message);
    },
  });

  return (
    <form
      className="flex flex-col gap-4"
      noValidate
      onSubmit={form.handleSubmit((v) => {
        setFormError(null);
        login.mutate(v);
      })}
    >
      <h1 className="text-xl font-semibold">{t("auth.login.title")}</h1>
      {formError && <Alert>{formError}</Alert>}
      <Field help="account.email" label={t("common.email")} error={form.formState.errors.email?.message}>
        <Input type="email" autoComplete="username" autoFocus {...form.register("email")} />
      </Field>
      <Field help="account.password" label={t("common.password")} error={form.formState.errors.password?.message}>
        <Input type="password" autoComplete="current-password" {...form.register("password")} />
      </Field>
      <Button type="submit" disabled={login.isPending}>
        {t("auth.login.submit")}
      </Button>
      {passkeysSupported() && (
        <>
          <p className="text-center text-xs text-muted-foreground">{t("auth.login.or")}</p>
          <div className="flex items-center gap-1">
            <Button
              type="button"
              variant="outline"
              className="flex-1"
              disabled={passkey.isPending}
              onClick={() => {
                setFormError(null);
                passkey.mutate();
              }}
            >
              {t("auth.login.passkey")}
            </Button>
            <HelpButton topic="account.passkey" label={t("auth.login.passkey")} />
          </div>
        </>
      )}
      <Link to="/forgot-password" className="text-center text-sm text-muted-foreground underline-offset-4 hover:underline">
        {t("auth.login.forgot")}
      </Link>
    </form>
  );
}
