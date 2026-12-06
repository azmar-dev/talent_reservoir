import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { Copy } from "lucide-react";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { api, call } from "@/api/client";
import { capabilityVariant, CHANNELS, socialQuery, type Channel, type SocialAccountView } from "@/api/social";
import { CardDesigner } from "@/components/card-designer";
import { Field } from "@/components/field";
import { isCancelled, useStepUp } from "@/components/step-up";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { HelpButton } from "@/help/help-button";
import { applyServerErrors, formatDateTime } from "@/lib/forms";

export const Route = createFileRoute("/_app/admin/social")({ component: SocialPage });

// Help topics per channel (the coverage test reads *_HELP maps).
const APP_ID_HELP = { facebook: "social.fbAppId", linkedin: "social.liAppId" };
const APP_SECRET_HELP = { facebook: "social.fbAppSecret", linkedin: "social.liAppSecret" };

function useRefresh() {
  const queryClient = useQueryClient();
  return () => queryClient.invalidateQueries({ queryKey: ["admin", "social"] });
}

function SocialPage() {
  const { t } = useTranslation();
  const social = useQuery(socialQuery());
  return (
    <div className="flex flex-col gap-6">
      <div>
        <h1 className="text-2xl font-semibold">{t("admin.social.title")}</h1>
        <p className="text-sm text-muted-foreground">{t("admin.social.intro")}</p>
      </div>
      {social.isError && <Alert>{social.error.message}</Alert>}
      {social.data &&
        CHANNELS.map((c) => {
          const account = social.data.channels.find((x) => x.channel === c);
          return account ? <ChannelCard key={c} channel={c} account={account} /> : null;
        })}
      {social.data && <Options announceFilled={social.data.announceFilled} />}
      <CardDesigner />
    </div>
  );
}

function ChannelCard({ channel, account: a }: { channel: Channel; account: SocialAccountView }) {
  const { t } = useTranslation();
  const stepUp = useStepUp();
  const refresh = useRefresh();
  const [error, setError] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);
  const fail = (e: Error) => {
    if (!isCancelled(e)) setError(e.message);
  };
  const connect = useMutation({
    mutationFn: () => stepUp(() => call(() => api.POST("/api/admin/social/{channel}/connect", { params: { path: { channel } } }))),
    onMutate: () => setError(null),
    // Off to Facebook or LinkedIn; they send the browser back to /admin/social/callback/<channel>.
    onSuccess: (r) => window.location.assign(r.authorizeUrl),
    onError: fail,
  });
  const check = useMutation({
    mutationFn: () => call(() => api.POST("/api/admin/social/{channel}/check", { params: { path: { channel } } })),
    onMutate: () => setError(null),
    onSuccess: () => void refresh(),
    onError: fail,
  });
  const disconnect = useMutation({
    mutationFn: () => call(() => api.POST("/api/admin/social/{channel}/disconnect", { params: { path: { channel } } })),
    onSuccess: () => void refresh(),
    onError: fail,
  });
  const name = t(`admin.social.channel.${channel}`);
  const connected = a.connectState === "Connected";

  return (
    <Card data-testid={`social-${channel}`}>
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle>{name}</CardTitle>
            <p className="text-sm text-muted-foreground">
              {a.pageName ? t("admin.social.postingTo", { page: a.pageName }) : t("admin.social.notConnected")}
            </p>
          </div>
          <div className="flex flex-wrap items-center gap-2">
            <HelpButton topic="social.status" label={t("admin.social.statusLabel")} />
            <Badge variant={capabilityVariant(a.capability)} data-testid="social-capability">
              {t(`admin.social.capability.${a.capability}`)}
            </Badge>
            {a.connectState !== "None" && a.connectState !== "Connected" && <Badge variant="neutral">{t(`admin.social.state.${a.connectState}`)}</Badge>}
          </div>
        </div>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        {!a.apiAvailable && <Alert variant="info">{t("admin.social.linkedinManual")}</Alert>}
        {error && <Alert>{error}</Alert>}
        {a.lastError && <Alert>{a.lastError}</Alert>}
        {a.connectState === "ChoosingPage" && <PageChoice channel={channel} account={a} />}
        <SettingsForm channel={channel} account={a} />
        {a.apiAvailable && (
          <div className="flex flex-col gap-1.5 text-sm">
            <div className="flex items-center gap-1">
              <span className="font-medium">{t("admin.social.redirectUri")}</span>
              <HelpButton topic="social.redirectUri" label={t("admin.social.redirectUri")} />
            </div>
            <div className="flex items-center gap-2">
              <code className="break-all rounded bg-muted px-2 py-1 text-xs" data-testid="redirect-uri">
                {a.redirectUri}
              </code>
              <Button
                size="sm"
                variant="outline"
                aria-label={t("admin.social.copy")}
                onClick={() => void navigator.clipboard.writeText(a.redirectUri).then(() => setCopied(true))}
              >
                <Copy className="size-4" aria-hidden />
              </Button>
              {copied && <span className="text-xs text-muted-foreground">{t("admin.social.copied")}</span>}
            </div>
          </div>
        )}
        {a.lastCheckAt && <p className="text-xs text-muted-foreground">{t("admin.social.checkedAt", { at: formatDateTime(a.lastCheckAt) })}</p>}
        {a.apiAvailable && (
          <div className="flex flex-wrap items-center gap-2">
            <HelpButton topic="social.connect" label={t("admin.social.connectHelp")} />
            <Button size="sm" disabled={!a.appId || !a.hasAppSecret || connect.isPending} onClick={() => connect.mutate()} data-testid="social-connect">
              {connected ? t("admin.social.reconnect") : t("admin.social.connect", { channel: name })}
            </Button>
            {connected && (
              <Button size="sm" variant="outline" disabled={check.isPending} onClick={() => check.mutate()}>
                {t("admin.social.check")}
              </Button>
            )}
            {a.connectState !== "None" && (
              <Button size="sm" variant="outline" disabled={disconnect.isPending} onClick={() => disconnect.mutate()}>
                {t("admin.social.disconnect")}
              </Button>
            )}
          </div>
        )}
      </CardContent>
    </Card>
  );
}

function SettingsForm({ channel, account: a }: { channel: Channel; account: SocialAccountView }) {
  const { t } = useTranslation();
  const stepUp = useStepUp();
  const refresh = useRefresh();
  const [formError, setFormError] = useState<string | null>(null);
  const [saved, setSaved] = useState(false);
  type Values = { appId: string; appSecret: string; organizationId: string; pageUrl: string };
  const form = useForm<Values>({
    defaultValues: { appId: a.appId ?? "", appSecret: "", organizationId: channel === "linkedin" ? (a.pageId ?? "") : "", pageUrl: a.pageUrl ?? "" },
  });
  const errors = form.formState.errors;
  const save = useMutation({
    mutationFn: (v: Values) => {
      const body = {
        appId: v.appId.trim() || null,
        appSecret: v.appSecret || null,
        organizationId: channel === "linkedin" ? v.organizationId.trim() || null : null,
        pageUrl: v.pageUrl.trim() || null,
      };
      return stepUp(() => call(() => api.PUT("/api/admin/social/{channel}", { params: { path: { channel } }, body })));
    },
    onMutate: () => {
      setFormError(null);
      setSaved(false);
    },
    onSuccess: () => {
      form.setValue("appSecret", "");
      setSaved(true);
      void refresh();
    },
    onError: (e) => {
      if (!isCancelled(e)) setFormError(applyServerErrors(e, form.setError, ["appId", "appSecret", "organizationId", "pageUrl"]));
    },
  });
  const p = channel === "facebook" ? "fb" : "li";

  return (
    <form className="flex flex-col gap-4" noValidate onSubmit={form.handleSubmit((v) => save.mutate(v))}>
      {formError && <Alert>{formError}</Alert>}
      {saved && <Alert variant="info">{t("admin.social.saved")}</Alert>}
      <div className="grid gap-4 sm:grid-cols-2">
        {a.apiAvailable && (
          <>
            <Field help={APP_ID_HELP[channel]} label={t(`admin.social.${p}.appId`)} error={errors.appId?.message}>
              <Input autoComplete="off" {...form.register("appId")} />
            </Field>
            <Field
              help={APP_SECRET_HELP[channel]}
              label={t(`admin.social.${p}.appSecret`)}
              error={errors.appSecret?.message}
              hint={a.hasAppSecret ? t("admin.social.secretKeep") : undefined}
            >
              <Input type="password" autoComplete="off" {...form.register("appSecret")} />
            </Field>
          </>
        )}
        {channel === "linkedin" && a.apiAvailable && (
          <Field help="social.liOrganizationId" label={t("admin.social.li.organizationId")} error={errors.organizationId?.message} hint={t("admin.social.li.organizationIdHint")}>
            <Input inputMode="numeric" {...form.register("organizationId")} />
          </Field>
        )}
        <Field help="social.pageUrl" label={t("admin.social.pageUrl")} error={errors.pageUrl?.message} hint={t(`admin.social.${p}.pageUrlHint`)}>
          <Input type="url" {...form.register("pageUrl")} />
        </Field>
      </div>
      <div>
        <Button type="submit" size="sm" variant="outline" disabled={save.isPending}>
          {t("common.save")}
        </Button>
      </div>
    </form>
  );
}

function PageChoice({ channel, account: a }: { channel: Channel; account: SocialAccountView }) {
  const { t } = useTranslation();
  const refresh = useRefresh();
  const [pageId, setPageId] = useState(a.pageChoices[0]?.id ?? "");
  const [error, setError] = useState<string | null>(null);
  const choose = useMutation({
    mutationFn: () => call(() => api.POST("/api/admin/social/{channel}/page", { params: { path: { channel } }, body: { pageId } })),
    onSuccess: () => void refresh(),
    onError: (e) => setError(e.message),
  });
  return (
    <fieldset className="flex flex-col gap-2 rounded-md border border-border p-3 text-sm">
      <legend className="flex items-center gap-1 px-1 font-medium">
        {t("admin.social.choosePage")} <HelpButton topic="social.choosePage" label={t("admin.social.choosePage")} />
      </legend>
      {error && <Alert>{error}</Alert>}
      {a.pageChoices.map((p) => (
        <label key={p.id} className="flex items-center gap-2">
          <input type="radio" name="page" value={p.id} checked={pageId === p.id} onChange={() => setPageId(p.id)} /> {p.name}
          <span className="font-mono text-xs text-muted-foreground">{p.id}</span>
        </label>
      ))}
      <div>
        <Button size="sm" disabled={!pageId || choose.isPending} onClick={() => choose.mutate()}>
          {t("admin.social.usePage")}
        </Button>
      </div>
    </fieldset>
  );
}

function Options({ announceFilled }: { announceFilled: boolean }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [error, setError] = useState<string | null>(null);
  const save = useMutation({
    mutationFn: (value: boolean) => call(() => api.PUT("/api/admin/social/options", { body: { announceFilled: value } })),
    onSuccess: (data) => queryClient.setQueryData(["admin", "social"], data),
    onError: (e) => setError(e.message),
  });
  return (
    <Card>
      <CardHeader>
        <CardTitle>{t("admin.social.options")}</CardTitle>
      </CardHeader>
      <CardContent className="flex flex-col gap-2 text-sm">
        {error && <Alert>{error}</Alert>}
        <label className="flex items-center gap-2">
          <input type="checkbox" checked={announceFilled} disabled={save.isPending} onChange={(e) => save.mutate(e.target.checked)} />
          {t("admin.social.announceFilled")}
          <HelpButton topic="social.announceFilled" label={t("admin.social.announceFilled")} />
        </label>
      </CardContent>
    </Card>
  );
}
