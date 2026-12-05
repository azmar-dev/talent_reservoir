import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation } from "@tanstack/react-query";
import { createFileRoute, Link } from "@tanstack/react-router";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { api, call } from "@/api/client";
import { Field } from "@/components/field";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";

export const Route = createFileRoute("/_public/forgot-password")({ component: ForgotPage });

function ForgotPage() {
  const { t } = useTranslation();
  const schema = z.object({ email: z.email(t("validation.email")) });
  const form = useForm<z.infer<typeof schema>>({ resolver: zodResolver(schema), defaultValues: { email: "" } });
  const send = useMutation({ mutationFn: (v: z.infer<typeof schema>) => call(() => api.POST("/api/auth/password/forgot", { body: v })) });

  return (
    <div className="flex flex-col gap-4">
      <h1 className="text-xl font-semibold">{t("auth.forgot.title")}</h1>
      {send.isSuccess ? (
        <Alert variant="success">{t("auth.forgot.sent")}</Alert>
      ) : (
        <form className="flex flex-col gap-4" noValidate onSubmit={form.handleSubmit((v) => send.mutate(v))}>
          <p className="text-sm text-muted-foreground">{t("auth.forgot.intro")}</p>
          {send.isError && <Alert>{send.error.message}</Alert>}
          <Field help="account.email" label={t("common.email")} error={form.formState.errors.email?.message}>
            <Input type="email" autoComplete="username" autoFocus {...form.register("email")} />
          </Field>
          <Button type="submit" disabled={send.isPending}>
            {t("auth.forgot.submit")}
          </Button>
        </form>
      )}
      <Link to="/login" className="text-center text-sm text-muted-foreground hover:underline">
        {t("auth.forgot.backToLogin")}
      </Link>
    </div>
  );
}
