import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, useNavigate } from "@tanstack/react-router";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { onAuthChanged } from "@/api/auth";
import { api, call } from "@/api/client";
import { Field } from "@/components/field";
import { useLinkParams } from "@/components/link-token";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { applyServerErrors } from "@/lib/forms";

export const Route = createFileRoute("/_public/accept-invite")({ component: AcceptInvitePage });

function AcceptInvitePage() {
  const { t } = useTranslation();
  const { token } = useLinkParams();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const [formError, setFormError] = useState<string | null>(null);

  const invite = useQuery({
    queryKey: ["invite", token],
    queryFn: () => call(() => api.POST("/api/auth/invites/inspect", { body: { token: token! } })),
    enabled: !!token,
    retry: false,
    staleTime: Infinity,
  });

  const schema = z
    .object({
      displayName: z.string().max(120),
      password: z.string().min(12, t("validation.passwordLength")),
      confirm: z.string(),
    })
    .refine((v) => v.password === v.confirm, { path: ["confirm"], message: t("validation.passwordMatch") });
  type Values = z.infer<typeof schema>;
  const form = useForm<Values>({ resolver: zodResolver(schema), values: { displayName: invite.data?.displayName ?? "", password: "", confirm: "" } });

  const accept = useMutation({
    mutationFn: (v: Values) =>
      call(() => api.POST("/api/auth/invites/accept", { body: { token: token!, password: v.password, displayName: v.displayName || null } })),
    onSuccess: async () => {
      await onAuthChanged(queryClient);
      await navigate({ to: "/setup-2fa" });
    },
    onError: (e) => setFormError(applyServerErrors(e, form.setError, ["password", "displayName"])),
  });

  if (!token) return <Alert>{t("auth.invite.missing")}</Alert>;
  if (invite.isPending) return <p className="text-sm text-muted-foreground">{t("common.loading")}</p>;
  if (invite.isError) return <Alert>{t("auth.invite.invalid")}</Alert>;

  return (
    <form
      className="flex flex-col gap-4"
      noValidate
      onSubmit={form.handleSubmit((v) => {
        setFormError(null);
        accept.mutate(v);
      })}
    >
      <h1 className="text-xl font-semibold">
        {invite.data.accountSetup ? t("auth.invite.setupTitle") : t("auth.invite.title", { org: invite.data.organizationName })}
      </h1>
      <p className="text-sm text-muted-foreground">
        {t(invite.data.accountSetup ? "auth.invite.setupIntro" : "auth.invite.intro", { email: invite.data.email })}
      </p>
      {formError && <Alert>{formError}</Alert>}
      {/* Lets password managers save the right account name. */}
      <input type="email" autoComplete="username" value={invite.data.email} readOnly hidden />
      <Field help="account.displayName" label={t("common.displayName")} error={form.formState.errors.displayName?.message}>
        <Input autoComplete="name" {...form.register("displayName")} />
      </Field>
      <Field help="account.newPassword" label={t("common.password")} error={form.formState.errors.password?.message} hint={t("validation.passwordLength")}>
        <Input type="password" autoComplete="new-password" autoFocus {...form.register("password")} />
      </Field>
      <Field help="account.newPassword" label={t("common.confirmPassword")} error={form.formState.errors.confirm?.message}>
        <Input type="password" autoComplete="new-password" {...form.register("confirm")} />
      </Field>
      <Button type="submit" disabled={accept.isPending}>
        {t("auth.invite.submit")}
      </Button>
    </form>
  );
}
