import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation } from "@tanstack/react-query";
import { createFileRoute, Link } from "@tanstack/react-router";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { api, call } from "@/api/client";
import { Field } from "@/components/field";
import { useLinkParams } from "@/components/link-token";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { applyServerErrors } from "@/lib/forms";

export const Route = createFileRoute("/_public/reset-password")({ component: ResetPage });

function ResetPage() {
  const { t } = useTranslation();
  const { uid, token } = useLinkParams();
  const [useRecovery, setUseRecovery] = useState(false);
  const [formError, setFormError] = useState<string | null>(null);
  const schema = z
    .object({ password: z.string().min(12, t("validation.passwordLength")), confirm: z.string(), code: z.string().min(1, t("validation.required")) })
    .refine((v) => v.password === v.confirm, { path: ["confirm"], message: t("validation.passwordMatch") });
  type Values = z.infer<typeof schema>;
  const form = useForm<Values>({ resolver: zodResolver(schema), defaultValues: { password: "", confirm: "", code: "" } });
  const reset = useMutation({
    mutationFn: (v: Values) =>
      call(() =>
        api.POST("/api/auth/password/reset", {
          body: {
            userId: uid!,
            token: token!,
            password: v.password,
            code: useRecovery ? null : v.code.replace(/\s/g, ""),
            recoveryCode: useRecovery ? v.code.trim() : null,
          },
        }),
      ),
    onError: (e) => setFormError(applyServerErrors(e, form.setError, ["password", "code"])),
  });

  if (!uid || !token) return <Alert>{t("auth.reset.missing")}</Alert>;
  if (reset.isSuccess)
    return (
      <div className="flex flex-col gap-4">
        <Alert variant="success">{t("auth.reset.done")}</Alert>
        <Button asChild>
          <Link to="/login">{t("auth.login.title")}</Link>
        </Button>
      </div>
    );

  return (
    <form
      className="flex flex-col gap-4"
      noValidate
      onSubmit={form.handleSubmit((v) => {
        setFormError(null);
        reset.mutate(v);
      })}
    >
      <h1 className="text-xl font-semibold">{t("auth.reset.title")}</h1>
      <p className="text-sm text-muted-foreground">{t("auth.reset.intro")}</p>
      {formError && <Alert>{formError}</Alert>}
      <Field help="account.newPassword" label={t("auth.reset.newPassword")} error={form.formState.errors.password?.message} hint={t("validation.passwordLength")}>
        <Input type="password" autoComplete="new-password" autoFocus {...form.register("password")} />
      </Field>
      <Field help="account.newPassword" label={t("common.confirmPassword")} error={form.formState.errors.confirm?.message}>
        <Input type="password" autoComplete="new-password" {...form.register("confirm")} />
      </Field>
      <Field help="account.code" label={useRecovery ? t("common.recoveryCode") : t("common.code")} error={form.formState.errors.code?.message}>
        <Input inputMode={useRecovery ? "text" : "numeric"} autoComplete="one-time-code" {...form.register("code")} />
      </Field>
      <Button variant="link" onClick={() => setUseRecovery(!useRecovery)}>
        {useRecovery ? t("auth.twoFactor.useCode") : t("auth.twoFactor.useRecovery")}
      </Button>
      <Button type="submit" disabled={reset.isPending}>
        {t("auth.reset.submit")}
      </Button>
    </form>
  );
}
