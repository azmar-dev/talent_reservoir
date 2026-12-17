import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { api, call, type Schemas } from "@/api/client";
import { Field } from "@/components/field";
import { isCancelled, useStepUp } from "@/components/step-up";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input, Select } from "@/components/ui/input";
import { HelpButton } from "@/help/help-button";
import { applyServerErrors, formatDateTime } from "@/lib/forms";

/**
 * Admin → System email (ADR 0029): how invitations, password resets and security notices are sent. The secret is
 * write-only: the API never returns it. Saving needs step-up; "Send test email" is run by the Worker and polled here.
 */
export const Route = createFileRoute("/_app/admin/email")({ component: EmailPage });

type View = Schemas["EmailSettingsView"];
type Transport = View["transport"];
type Security = View["smtpSecurity"];

const emailQuery = () => ({
  queryKey: ["admin", "email"],
  queryFn: () => call(() => api.GET("/api/admin/email")),
});

function EmailPage() {
  const { t } = useTranslation();
  const settings = useQuery({ ...emailQuery(), refetchInterval: (q) => (q.state.data?.testStatus === "Pending" ? 3000 : false) });
  return (
    <div className="flex flex-col gap-6">
      <div>
        <h1 className="text-2xl font-semibold">{t("admin.email.title")}</h1>
        <p className="text-sm text-muted-foreground">{t("admin.email.intro")}</p>
      </div>
      {settings.isError && <Alert>{settings.error.message}</Alert>}
      {settings.data && <SettingsForm view={settings.data} />}
      {settings.data && <TestCard view={settings.data} />}
    </div>
  );
}

type Form = {
  transport: Transport;
  fromAddress: string;
  graphTenantId: string;
  graphClientId: string;
  smtpHost: string;
  smtpPort: number;
  smtpSecurity: Security;
  smtpUsername: string;
  secret: string;
};

const toForm = (v: View): Form => ({
  transport: v.transport,
  fromAddress: v.fromAddress ?? "",
  graphTenantId: v.graphTenantId ?? "",
  graphClientId: v.graphClientId ?? "",
  smtpHost: v.smtpHost ?? "",
  smtpPort: Number(v.smtpPort ?? 587),
  smtpSecurity: v.smtpSecurity,
  smtpUsername: v.smtpUsername ?? "",
  secret: "",
});

const FIELDS = ["transport", "fromAddress", "graphTenantId", "graphClientId", "smtpHost", "smtpPort", "smtpSecurity", "smtpUsername", "secret"] as const;

function SettingsForm({ view: v }: { view: View }) {
  const { t } = useTranslation();
  const stepUp = useStepUp();
  const queryClient = useQueryClient();
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);
  const form = useForm<Form>({ defaultValues: toForm(v) });
  const transport = form.watch("transport");
  const save = useMutation({
    mutationFn: (f: Form) =>
      stepUp(() =>
        call(() =>
          api.PUT("/api/admin/email", {
            body: {
              transport: f.transport,
              fromAddress: f.fromAddress || null,
              graphTenantId: f.graphTenantId || null,
              graphClientId: f.graphClientId || null,
              smtpHost: f.smtpHost || null,
              smtpPort: f.transport === "Smtp" ? Number(f.smtpPort) : null,
              smtpSecurity: f.smtpSecurity,
              smtpUsername: f.smtpUsername || null,
              secret: f.secret || null,
            },
          }),
        ),
      ),
    onMutate: () => setMessage(null),
    onSuccess: (next) => {
      queryClient.setQueryData(["admin", "email"], next);
      form.reset(toForm(next)); // clears the secret field: it is never shown again
      setMessage({ ok: true, text: t("admin.email.saved") });
    },
    onError: (e) => {
      if (isCancelled(e)) return;
      const text = applyServerErrors(e, form.setError, FIELDS);
      setMessage(text ? { ok: false, text } : null);
    },
  });
  const errors = form.formState.errors;
  const secretHint = v.secretSet && v.transport === transport
    ? t("admin.email.secretSaved", { at: formatDateTime(v.secretUpdatedAt) })
    : undefined;

  return (
    <Card data-help-scope>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
          {t("admin.email.settings")} <HelpButton topic="email.transport" label={t("admin.email.settings")} />
        </CardTitle>
        {v.updatedAt && <p className="text-sm text-muted-foreground">{t("admin.email.updatedAt", { at: formatDateTime(v.updatedAt) })}</p>}
      </CardHeader>
      <CardContent>
        <form className="flex max-w-xl flex-col gap-4" onSubmit={form.handleSubmit((f) => save.mutate(f))} noValidate autoComplete="off">
          <Field help="email.transport" label={t("admin.email.transport")} error={errors.transport?.message}>
            <Select {...form.register("transport")} data-testid="email-transport">
              <option value="ServerDefault">{t("admin.email.transports.ServerDefault")}</option>
              <option value="Graph">{t("admin.email.transports.Graph")}</option>
              <option value="Smtp">{t("admin.email.transports.Smtp")}</option>
            </Select>
          </Field>

          {transport === "ServerDefault" && <Alert variant="info">{t("admin.email.serverDefaultInfo")}</Alert>}

          {transport === "Graph" && (
            <>
              <Alert variant="info">{t("admin.email.graphInfo")}</Alert>
              <Field help="email.graphTenantId" label={t("admin.email.graphTenantId")} error={errors.graphTenantId?.message}>
                <Input {...form.register("graphTenantId")} spellCheck={false} />
              </Field>
              <Field help="email.graphClientId" label={t("admin.email.graphClientId")} error={errors.graphClientId?.message}>
                <Input {...form.register("graphClientId")} spellCheck={false} />
              </Field>
            </>
          )}

          {transport === "Smtp" && (
            <>
              <Field help="email.smtpHost" label={t("admin.email.smtpHost")} error={errors.smtpHost?.message}>
                <Input {...form.register("smtpHost")} spellCheck={false} placeholder="smtp.example.com" />
              </Field>
              <div className="grid grid-cols-2 gap-4">
                <Field help="email.smtpPort" label={t("admin.email.smtpPort")} error={errors.smtpPort?.message}>
                  <Input type="number" min={1} max={65535} {...form.register("smtpPort")} />
                </Field>
                <Field help="email.smtpSecurity" label={t("admin.email.smtpSecurity")} error={errors.smtpSecurity?.message}>
                  <Select {...form.register("smtpSecurity")}>
                    <option value="StartTls">{t("admin.email.securities.StartTls")}</option>
                    <option value="SslOnConnect">{t("admin.email.securities.SslOnConnect")}</option>
                    {v.insecureSmtpAllowed && <option value="None">{t("admin.email.securities.None")}</option>}
                  </Select>
                </Field>
              </div>
              <Field help="email.smtpUsername" label={t("admin.email.smtpUsername")} error={errors.smtpUsername?.message}>
                <Input {...form.register("smtpUsername")} spellCheck={false} autoComplete="off" />
              </Field>
            </>
          )}

          {transport !== "ServerDefault" && (
            <>
              <Field help="email.fromAddress" label={t(transport === "Graph" ? "admin.email.graphSender" : "admin.email.fromAddress")} error={errors.fromAddress?.message}>
                <Input type="email" {...form.register("fromAddress")} spellCheck={false} placeholder="no-reply@example.com" />
              </Field>
              <Field
                help="email.secret"
                label={t(transport === "Graph" ? "admin.email.graphSecret" : "admin.email.smtpPassword")}
                error={errors.secret?.message}
                hint={secretHint ?? t("admin.email.secretHint")}
              >
                <Input type="password" {...form.register("secret")} autoComplete="new-password" data-testid="email-secret" />
              </Field>
            </>
          )}

          {message && <Alert variant={message.ok ? "success" : undefined}>{message.text}</Alert>}
          <div>
            <Button type="submit" disabled={save.isPending} data-testid="email-save">
              {t("common.save")}
            </Button>
          </div>
        </form>
      </CardContent>
    </Card>
  );
}

const testVariant = (s: View["testStatus"]) => (s === "Succeeded" ? "healthy" : s === "Failed" ? "unhealthy" : s === "Pending" ? "degraded" : "neutral");

function TestCard({ view: v }: { view: View }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const test = useMutation({
    mutationFn: () => call(() => api.POST("/api/admin/email/test")),
    onSuccess: (next) => queryClient.setQueryData(["admin", "email"], next),
  });
  // A stalled test (no Worker picked it up) can be asked for again; the API allows it once the wait is over.
  const pending = v.testStatus === "Pending" && !v.testStalled;
  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
          {t("admin.email.test")} <HelpButton topic="email.test" label={t("admin.email.test")} />
        </CardTitle>
        <p className="text-sm text-muted-foreground">{t("admin.email.testIntro")}</p>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <div className="flex items-center gap-3" data-testid="email-test-status">
          <Badge variant={testVariant(v.testStatus)}>{t(`admin.email.testStatus.${v.testStatus}`)}</Badge>
          {v.testCompletedAt && <span className="text-sm text-muted-foreground">{formatDateTime(v.testCompletedAt)}</span>}
        </div>
        {v.testMessage && <p className={v.testStatus === "Failed" ? "text-sm text-danger" : "text-sm text-muted-foreground"}>{v.testMessage}</p>}
        {v.testStalled && <Alert data-testid="email-test-stalled">{t("admin.email.testStalled")}</Alert>}
        {test.isError && <Alert>{test.error.message}</Alert>}
        <div>
          <Button variant="outline" disabled={test.isPending || pending} onClick={() => test.mutate()} data-testid="email-test">
            {pending ? t("admin.email.testing") : t("admin.email.sendTest")}
          </Button>
        </div>
      </CardContent>
    </Card>
  );
}
