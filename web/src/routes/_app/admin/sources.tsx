import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { useId, useRef, useState } from "react";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { useMe } from "@/api/auth";
import { api, call } from "@/api/client";
import { fileToBase64, MAIL_SOURCE_MODES, mailMessagesQuery, mailSourcesQuery, syncState, testVariant, type MailSource, type MailSourceMode, IMAP_PRESETS, formatFingerprint, type ImapPreset, type ImapSecurity } from "@/api/mail-sources";
import { Field } from "@/components/field";
import { HelpButton } from "@/help/help-button";
import { isCancelled, useStepUp } from "@/components/step-up";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input, Select } from "@/components/ui/input";
import { Table, Td, Th } from "@/components/ui/table";
import { applyServerErrors, formatDateTime } from "@/lib/forms";

export const Route = createFileRoute("/_app/admin/sources")({ component: SourcesPage });

function SourcesPage() {
  const { t } = useTranslation();
  const sources = useQuery(mailSourcesQuery());
  const [adding, setAdding] = useState(false);

  return (
    <div className="flex flex-col gap-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-2xl font-semibold">{t("admin.sources.title")}</h1>
          <p className="text-sm text-muted-foreground">{t("admin.sources.intro")}</p>
        </div>
        {!adding && <Button onClick={() => setAdding(true)}>{t("admin.sources.add")}</Button>}
      </div>
      {adding && <SourceForm onDone={() => setAdding(false)} />}
      {sources.isError && <Alert>{sources.error.message}</Alert>}
      {sources.data?.length === 0 && !adding && <p className="text-sm text-muted-foreground">{t("admin.sources.none")}</p>}
      {(sources.data ?? []).map((s) => (
        <SourceCard key={s.id} source={s} />
      ))}
    </div>
  );
}

function SourceCard({ source: s }: { source: MailSource }) {
  const { t } = useTranslation();
  const { data: me } = useMe();
  const queryClient = useQueryClient();
  const [editing, setEditing] = useState(false);
  const [trust, setTrust] = useState<string | undefined>(undefined);
  const [showMessages, setShowMessages] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const path = { params: { path: { id: s.id } } };
  const act = useMutation({
    mutationFn: (fn: () => Promise<unknown>) => fn(),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ["admin", "mail-sources"] }),
    onError: (e) => setError(e.message),
  });
  const run = (fn: () => Promise<unknown>) => {
    setError(null);
    act.mutate(fn);
  };
  const state = syncState(s);

  return (
    <Card data-testid="mail-source">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle>{s.name}</CardTitle>
            <p className="text-sm break-all text-muted-foreground">
              {s.address} · {s.folder} · {t(`admin.sources.kinds.${s.kind}`, { defaultValue: s.kind })}
            </p>
          </div>
          <div className="flex flex-wrap items-center gap-1">
            <HelpButton topic="sources.status" label={t("admin.sources.statusLabel")} />
            <Badge variant={s.enabled ? "healthy" : "neutral"}>{s.enabled ? t("admin.sources.enabled") : t("admin.sources.disabled")}</Badge>
            {state === "error" && <Badge variant="unhealthy">{t("admin.sources.failing")}</Badge>}
            {state === "waiting" && <Badge variant="degraded">{t("admin.sources.waiting")}</Badge>}
          </div>
        </div>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        {editing ? (
          <SourceForm source={s} trustCertificate={trust} onDone={() => { setEditing(false); setTrust(undefined); }} />
        ) : (
          <>
            <dl className="grid gap-x-6 gap-y-2 text-sm sm:grid-cols-2">
              <Item label={t("admin.sources.mode")} value={t(`admin.sources.modes.${s.mode}`)} />
              <Item label={t("admin.sources.credential")} value={s.credentialSummary ?? "—"} />
              {s.kind === "Imap" && s.imap ? (
                <>
                  <Item label={t("admin.sources.imapServer")} value={`${s.imap.host}:${s.imap.port} · ${t(`admin.sources.securities.${s.imap.security}`)}`} mono />
                  <Item label={t("admin.sources.imapUsername")} value={s.imap.username ?? s.address} mono />
                  {s.imap.certificatePin && <Item label={t("admin.sources.certificatePin")} value={formatFingerprint(s.imap.certificatePin)} mono />}
                </>
              ) : s.kind === "Gmail" ? (
                <Item label={s.authMethod === "ServiceAccount" ? t("admin.sources.serviceAccount") : t("admin.sources.oauthClientId")} value={s.clientId ?? "—"} mono />
              ) : (
                <>
                  <Item label={t("admin.sources.tenantId")} value={s.tenantId ?? "—"} mono />
                  <Item label={t("admin.sources.clientId")} value={s.clientId ?? "—"} mono />
                </>
              )}
              <Item label={t("admin.sources.lastSuccess")} value={formatDateTime(s.lastSuccessAt, me?.timeZone)} />
              <Item label={t("admin.sources.messages")} value={`${s.messageCount}${s.lastMessageAt ? ` · ${formatDateTime(s.lastMessageAt, me?.timeZone)}` : ""}`} />
              {s.backfillBefore && <Item label={t("admin.sources.backfillBefore")} value={formatDateTime(s.backfillBefore, me?.timeZone)} />}
            </dl>
            {s.lastError && (
              <Alert>
                {t("admin.sources.lastError")}: {s.lastError}
              </Alert>
            )}
            <div className="flex flex-col gap-1 text-sm" data-testid="test-result">
              <div className="flex items-center gap-2">
                <span className="font-medium">{t("admin.sources.test")}</span>
                <HelpButton topic="sources.test" label={t("admin.sources.test")} />
                <Badge variant={testVariant(s.testStatus)}>{t(`admin.sources.testStatus.${s.testStatus}`)}</Badge>
              </div>
              {s.testMessage && <p className={s.testStatus === "Failed" ? "text-danger" : "text-muted-foreground"}>{s.testMessage}</p>}
              {!s.enabled && !s.canEnable && <p className="text-xs text-muted-foreground">{t("admin.sources.testFirst")}</p>}
            </div>
            {s.kind === "Gmail" && s.authMethod === "OAuthConsent" && <GoogleConnect source={s} />}
            {s.kind === "Imap" && s.imap?.seenCertificate && (
              <div className="flex flex-col gap-2 rounded-md border border-border p-3 text-sm" data-testid="seen-certificate">
                <span className="flex items-center gap-1 font-medium">
                  {t("admin.sources.seenCertificate")} <HelpButton topic="sources.certificatePin" label={t("admin.sources.certificatePin")} />
                </span>
                <code className="break-all text-xs">{formatFingerprint(s.imap.seenCertificate)}</code>
                <Button size="sm" variant="outline" className="self-start" onClick={() => { setTrust(s.imap!.seenCertificate!); setEditing(true); }}>
                  {t("admin.sources.trustCertificate")}
                </Button>
              </div>
            )}
            {error && <Alert>{error}</Alert>}
            <div className="flex flex-wrap items-center gap-2">
              <HelpButton topic="sources.actions" label={t("admin.sources.actionsLabel")} />
              <Button size="sm" variant="outline" disabled={act.isPending || s.testStatus === "Pending"} onClick={() => run(() => call(() => api.POST("/api/admin/mail-sources/{id}/test", path)))}>
                {s.testStatus === "Pending" ? t("admin.sources.testing") : t("admin.sources.runTest")}
              </Button>
              {s.enabled ? (
                <Button size="sm" variant="outline" disabled={act.isPending} onClick={() => run(() => call(() => api.POST("/api/admin/mail-sources/{id}/disable", path)))}>
                  {t("admin.sources.disable")}
                </Button>
              ) : (
                <Button size="sm" disabled={act.isPending || !s.canEnable} onClick={() => run(() => call(() => api.POST("/api/admin/mail-sources/{id}/enable", path)))}>
                  {t("admin.sources.enable")}
                </Button>
              )}
              {s.enabled && (
                <Button
                  size="sm"
                  variant="outline"
                  disabled={act.isPending}
                  data-testid="source-sync-now"
                  onClick={() => run(() => call(() => api.POST("/api/admin/mail-sources/{id}/sync-now", path)))}
                >
                  {t("admin.sources.syncNow")}
                </Button>
              )}
              <Button size="sm" variant="outline" onClick={() => setEditing(true)}>
                {t("common.edit")}
              </Button>
              <Button
                size="sm"
                variant="outline"
                disabled={act.isPending}
                onClick={() => {
                  if (window.confirm(t("admin.sources.confirmResync"))) run(() => call(() => api.POST("/api/admin/mail-sources/{id}/resync", path)));
                }}
              >
                {t("admin.sources.resync")}
              </Button>
              <Button size="sm" variant="outline" aria-expanded={showMessages} onClick={() => setShowMessages((v) => !v)}>
                {showMessages ? t("admin.sources.hideMessages") : t("admin.sources.showMessages")}
              </Button>
            </div>
            {showMessages && <Messages id={s.id} />}
          </>
        )}
      </CardContent>
    </Card>
  );
}

/**
 * Google consent (ADR 0019): open Google's page, allow read-only access with the mailbox's account, then paste the
 * address the browser ends up on. The Worker finishes the connection during the connection test that follows.
 */
function GoogleConnect({ source: s }: { source: MailSource }) {
  const { t } = useTranslation();
  const stepUp = useStepUp();
  const queryClient = useQueryClient();
  const [started, setStarted] = useState<{ url: string; redirectUri: string } | null>(null);
  const [returnUrl, setReturnUrl] = useState("");
  const [error, setError] = useState<string | null>(null);
  const returnId = useId();
  const path = { params: { path: { id: s.id } } };
  const connect = useMutation({
    mutationFn: () => stepUp(() => call(() => api.POST("/api/admin/mail-sources/{id}/google/connect", path))),
    onSuccess: (r) => {
      setError(null);
      setStarted(r);
      window.open(r.url, "_blank", "noopener,noreferrer");
    },
    onError: (e) => !isCancelled(e) && setError(e.message),
  });
  const complete = useMutation({
    mutationFn: () => stepUp(() => call(() => api.POST("/api/admin/mail-sources/{id}/google/complete", { ...path, body: { returnUrl } }))),
    onSuccess: () => {
      setStarted(null);
      setReturnUrl("");
      void queryClient.invalidateQueries({ queryKey: ["admin", "mail-sources"] });
    },
    onError: (e) => setError(e.message),
  });
  return (
    <div className="flex flex-col gap-2 rounded-md border border-border p-3 text-sm" data-testid="google-connect">
      <div className="flex flex-wrap items-center gap-2">
        <HelpButton topic="sources.googleConnect" label={t("admin.sources.googleConnect")} />
        <Button size="sm" variant="outline" disabled={connect.isPending} onClick={() => connect.mutate()}>
          {t("admin.sources.googleConnect")}
        </Button>
      </div>
      {started && (
        <>
          <p className="text-muted-foreground">{t("admin.sources.googleSteps", { redirect: started.redirectUri })}</p>
          <p>
            <a className="text-primary underline" href={started.url} target="_blank" rel="noopener noreferrer">
              {t("admin.sources.googleOpenAgain")}
            </a>
          </p>
          <div className="flex flex-col gap-1">
            <span className="flex items-center gap-1 font-medium">
              <label htmlFor={returnId}>{t("admin.sources.googleReturnUrl")}</label>
              <HelpButton topic="sources.googleReturnUrl" label={t("admin.sources.googleReturnUrl")} />
            </span>
            <Input id={returnId} autoComplete="off" spellCheck={false} placeholder={`${started.redirectUri}/?state=…&code=…`} value={returnUrl} onChange={(e) => setReturnUrl(e.target.value)} />
          </div>
          <div>
            <Button size="sm" disabled={complete.isPending || returnUrl.trim() === ""} onClick={() => complete.mutate()}>
              {t("admin.sources.googleFinish")}
            </Button>
          </div>
        </>
      )}
      {error && <Alert>{error}</Alert>}
    </div>
  );
}

function Item({ label, value, mono }: { label: string; value: string; mono?: boolean }) {
  return (
    <div className="flex flex-col">
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className={mono ? "font-mono text-xs break-all" : "break-words"}>{value}</dd>
    </div>
  );
}

function Messages({ id }: { id: string }) {
  const { t } = useTranslation();
  const { data: me } = useMe();
  const messages = useQuery(mailMessagesQuery(id));
  if (messages.isError) return <Alert>{messages.error.message}</Alert>;
  if (!messages.data) return null;
  if (messages.data.length === 0) return <p className="text-sm text-muted-foreground">{t("admin.sources.noMessages")}</p>;
  return (
    <Table data-testid="mail-messages">
      <thead>
        <tr>
          <Th>{t("admin.sources.received")}</Th>
          <Th>{t("admin.sources.from")}</Th>
          <Th>{t("admin.sources.subject")}</Th>
          <Th>{t("admin.sources.job")}</Th>
          <Th>{t("admin.sources.attachments")}</Th>
        </tr>
      </thead>
      <tbody>
        {messages.data.map((m) => (
          <tr key={m.id}>
            <Td className="whitespace-nowrap">{formatDateTime(m.receivedAt, me?.timeZone)}</Td>
            <Td className="break-all">{m.fromName ? `${m.fromName} <${m.fromAddress ?? ""}>` : (m.fromAddress ?? "—")}</Td>
            <Td>
              {/* Rendered as text by React: subjects are untrusted input. */}
              <span className="break-words">{m.subject ?? "—"}</span>
              <div className="mt-1 flex flex-wrap gap-1">
                {m.isBacklog && <Badge variant="neutral">{t("admin.sources.backlog")}</Badge>}
                {m.duplicateOfId && <Badge variant="neutral">{t("admin.sources.duplicate")}</Badge>}
              </div>
            </Td>
            <Td>
              {m.jobCode ? (
                <span className="flex flex-col gap-1">
                  <span className="font-mono text-xs">{m.jobCode}</span>
                  <Badge variant={m.jobMatch === "Exact" ? "healthy" : "degraded"}>{t(`admin.sources.match.${m.jobMatch}`, { defaultValue: m.jobMatch })}</Badge>
                </span>
              ) : (
                <span className="text-muted-foreground">{m.isBacklog ? "—" : t("admin.sources.unassigned")}</span>
              )}
            </Td>
            <Td>{m.attachmentCount}</Td>
          </tr>
        ))}
      </tbody>
    </Table>
  );
}

const GUID = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
const GOOGLE_CLIENT = /^[0-9]{6,20}-[a-z0-9]{10,64}\.apps\.googleusercontent\.com$/;
const DOMAIN = /^(?=.{1,253}$)[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}[A-Za-z0-9])?)+$/;

type Kind = "Graph" | "Gmail" | "Imap";
const HOST = /^(?=.{1,253}$)[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}[A-Za-z0-9])?)*$|^[0-9a-fA-F:.]+$/;
const PIN = /^[0-9A-Fa-f]{64}$/;

function SourceForm({ source, onDone, trustCertificate }: { source?: MailSource; onDone: () => void; trustCertificate?: string }) {
  const { t } = useTranslation();
  const stepUp = useStepUp();
  const queryClient = useQueryClient();
  const editing = source !== undefined;
  const [formError, setFormError] = useState<string | null>(null);
  const [credentialType, setCredentialType] = useState<"certificate" | "secret">(source?.credentialSummary?.startsWith("Client secret") ? "secret" : "certificate");
  const [changeCredentials, setChangeCredentials] = useState(!editing);
  const [kind, setKind] = useState<Kind>(source?.kind === "Gmail" || source?.kind === "Imap" ? source.kind : "Graph");
  const [preset, setPreset] = useState<ImapPreset>("custom");
  const [gmailMethod, setGmailMethod] = useState<"ServiceAccount" | "OAuthConsent">(source?.authMethod === "OAuthConsent" ? "OAuthConsent" : "ServiceAccount");
  const kindId = useId();
  // The resolver may outlive a render: it reads the current choices through a ref.
  const choices = useRef({ kind, gmailMethod, changeCredentials });
  choices.current = { kind, gmailMethod, changeCredentials };

  const schema = z
    .object({
      name: z.string().trim().min(1, t("validation.required")).max(100),
      address: z.email(t("validation.email")),
      folder: z.string().trim().min(1, t("validation.required")).max(200),
      mode: z.enum(["Both", "Live", "Backfill"]),
      credentials: z.object({
        tenantId: z.string().trim(),
        clientId: z.string().trim(),
        clientSecret: z.string().max(1024),
        certificatePfxBase64: z.string(),
        certificatePassword: z.string().max(256),
      }),
      gmail: z.object({
        serviceAccountJson: z.string().max(16 * 1024),
        clientId: z.string().trim().max(255),
        clientSecret: z.string().max(256),
      }),
      imap: z.object({
        host: z.string().trim().max(253),
        port: z.string().trim(),
        security: z.enum(["Tls", "StartTls"]),
        username: z.string().trim().max(255),
        password: z.string().max(1024),
        certificatePin: z.string().trim().max(200),
      }),
    })
    .superRefine((v, ctx) => {
      const { kind, gmailMethod, changeCredentials } = choices.current;
      if (kind === "Imap") {
        if (!HOST.test(v.imap.host)) ctx.addIssue({ code: "custom", path: ["imap", "host"], message: t("admin.sources.hostInvalid") });
        const port = Number(v.imap.port);
        if (!Number.isInteger(port) || port < 1 || port > 65535) ctx.addIssue({ code: "custom", path: ["imap", "port"], message: t("admin.sources.portInvalid") });
        const pin = v.imap.certificatePin.replace(/[:\s]/g, "");
        if (pin && !PIN.test(pin)) ctx.addIssue({ code: "custom", path: ["imap", "certificatePin"], message: t("admin.sources.pinInvalid") });
        if (!editing && !v.imap.password) ctx.addIssue({ code: "custom", path: ["imap", "password"], message: t("validation.required") });
        return;
      }
      if (!changeCredentials) return;
      if (kind === "Graph") {
        if (!GUID.test(v.credentials.tenantId) && !DOMAIN.test(v.credentials.tenantId))
          ctx.addIssue({ code: "custom", path: ["credentials", "tenantId"], message: t("admin.sources.tenantIdInvalid") });
        if (!GUID.test(v.credentials.clientId)) ctx.addIssue({ code: "custom", path: ["credentials", "clientId"], message: t("admin.sources.clientIdInvalid") });
      } else if (gmailMethod === "OAuthConsent" && !GOOGLE_CLIENT.test(v.gmail.clientId)) {
        ctx.addIssue({ code: "custom", path: ["gmail", "clientId"], message: t("admin.sources.oauthClientIdInvalid") });
      }
    });
  type Values = z.infer<typeof schema>;
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: {
      name: source?.name ?? "",
      address: source?.address ?? "",
      folder: source?.folder ?? "Inbox",
      mode: (source?.mode ?? "Both") as MailSourceMode,
      credentials: { tenantId: source?.tenantId ?? "", clientId: source?.clientId ?? "", clientSecret: "", certificatePfxBase64: "", certificatePassword: "" },
      gmail: { serviceAccountJson: "", clientId: source?.authMethod === "OAuthConsent" ? (source.clientId ?? "") : "", clientSecret: "" },
      imap: {
        host: source?.imap?.host ?? "",
        port: String(source?.imap?.port ?? 993),
        security: (source?.imap?.security ?? "Tls") as ImapSecurity,
        username: source?.imap?.username ?? "",
        password: "",
        certificatePin: formatFingerprint(trustCertificate ?? source?.imap?.certificatePin),
      },
    },
  });
  const errors = form.formState.errors;

  const save = useMutation({
    mutationFn: (v: Values) => {
      const c = v.credentials;
      const credentials = changeCredentials
        ? {
            tenantId: c.tenantId,
            clientId: c.clientId,
            clientSecret: credentialType === "secret" ? c.clientSecret || null : null,
            certificatePfxBase64: credentialType === "certificate" ? c.certificatePfxBase64 || null : null,
            certificatePassword: credentialType === "certificate" ? c.certificatePassword || null : null,
          }
        : null;
      const gmail =
        kind === "Gmail" && changeCredentials
          ? {
              method: gmailMethod,
              serviceAccountJson: gmailMethod === "ServiceAccount" ? v.gmail.serviceAccountJson || null : null,
              clientId: gmailMethod === "OAuthConsent" ? v.gmail.clientId || null : null,
              clientSecret: gmailMethod === "OAuthConsent" ? v.gmail.clientSecret || null : null,
            }
          : null;
      const imap =
        kind === "Imap"
          ? {
              host: v.imap.host,
              port: Number(v.imap.port),
              security: v.imap.security,
              username: v.imap.username || null,
              password: v.imap.password || null,
              certificatePin: v.imap.certificatePin.replace(/[:\s]/g, "") || null,
            }
          : null;
      const base = { name: v.name, address: v.address, folder: v.folder, mode: v.mode, credentials: kind === "Graph" ? credentials : null, gmail, imap };
      return stepUp(() =>
        editing
          ? call(() => api.PUT("/api/admin/mail-sources/{id}", { params: { path: { id: source.id } }, body: base }))
          : call(() => api.POST("/api/admin/mail-sources", { body: { ...base, kind } })),
      );
    },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ["admin", "mail-sources"] });
      onDone();
    },
    onError: (e) => {
      if (isCancelled(e)) return;
      setFormError(
        applyServerErrors(e, form.setError, [
          "name",
          "address",
          "folder",
          "mode",
          "credentials.tenantId",
          "credentials.clientId",
          "credentials.clientSecret",
          "credentials.certificatePfxBase64",
          "credentials.certificatePassword",
          "gmail.serviceAccountJson",
          "gmail.clientId",
          "gmail.clientSecret",
          "imap.host",
          "imap.port",
          "imap.security",
          "imap.username",
          "imap.password",
          "imap.certificatePin",
        ]),
      );
    },
  });

  return (
    <Card>
      <CardHeader>
        <CardTitle>{editing ? t("admin.sources.editTitle") : t("admin.sources.addTitle")}</CardTitle>
      </CardHeader>
      <CardContent>
        <form
          className="flex flex-col gap-4"
          noValidate
          onSubmit={form.handleSubmit((v) => {
            setFormError(null);
            save.mutate(v);
          })}
        >
          {!editing && (
            <div className="flex flex-col gap-1 text-sm">
              <span className="flex items-center gap-1 font-medium">
                <label htmlFor={kindId}>{t("admin.sources.kind")}</label>
                <HelpButton topic="sources.kind" label={t("admin.sources.kind")} />
              </span>
              <Select
                id={kindId}
                className="sm:w-80"
                value={kind}
                onChange={(e) => {
                  const next = e.target.value as Kind;
                  setKind(next);
                  const folder = form.getValues("folder");
                  if (next !== "Graph" && folder === "Inbox") form.setValue("folder", "INBOX");
                  if (next === "Graph" && folder === "INBOX") form.setValue("folder", "Inbox");
                }}
              >
                <option value="Graph">{t("admin.sources.kinds.Graph")}</option>
                <option value="Gmail">{t("admin.sources.kinds.Gmail")}</option>
                <option value="Imap">{t("admin.sources.kinds.Imap")}</option>
              </Select>
            </div>
          )}
          <div className="grid gap-4 sm:grid-cols-2">
            <Field help="sources.name" label={t("admin.sources.name")} error={errors.name?.message}>
              <Input {...form.register("name")} />
            </Field>
            <Field help="sources.address" label={t("admin.sources.address")} error={errors.address?.message} hint={t("admin.sources.addressHint")}>
              <Input type="email" autoComplete="off" {...form.register("address")} />
            </Field>
            <Field help="sources.folder" label={kind === "Gmail" ? t("admin.sources.label") : t("admin.sources.folder")} error={errors.folder?.message}
              hint={kind === "Gmail" ? t("admin.sources.labelHint") : t("admin.sources.folderHint")}>
              <Input {...form.register("folder")} />
            </Field>
            <Field help="sources.mode" label={t("admin.sources.mode")} error={errors.mode?.message} hint={t("admin.sources.modeHint")}>
              <Select {...form.register("mode")}>
                {MAIL_SOURCE_MODES.map((m) => (
                  <option key={m} value={m}>
                    {t(`admin.sources.modes.${m}`)}
                  </option>
                ))}
              </Select>
            </Field>
          </div>

          {kind === "Imap" && (
            <fieldset className="flex flex-col gap-4 rounded-md border border-border p-4">
              <legend className="flex items-center gap-1 px-1 text-sm font-medium">
                {t("admin.sources.imapServer")} <HelpButton topic="sources.imapServer" label={t("admin.sources.imapServer")} />
              </legend>
              <p className="text-xs text-muted-foreground">{t("admin.sources.imapServerHint")}</p>
              <Field help="sources.imapPreset" label={t("admin.sources.imapPreset")} hint={preset !== "custom" && ["gmail", "outlook", "proton"].includes(preset) ? t(`admin.sources.presetNotes.${preset}`) : undefined}>
                <Select
                  value={preset}
                  onChange={(e) => {
                    const next = e.target.value as ImapPreset;
                    setPreset(next);
                    const p = IMAP_PRESETS[next];
                    if (!p) return;
                    form.setValue("imap.host", p.host);
                    form.setValue("imap.port", String(p.port));
                    form.setValue("imap.security", p.security);
                  }}
                >
                  {(Object.keys(IMAP_PRESETS) as ImapPreset[]).map((p) => (
                    <option key={p} value={p}>
                      {t(`admin.sources.presets.${p}`)}
                    </option>
                  ))}
                </Select>
              </Field>
              <div className="grid gap-4 sm:grid-cols-2">
                <Field help="sources.imapHost" label={t("admin.sources.imapHost")} error={errors.imap?.host?.message}>
                  <Input autoComplete="off" {...form.register("imap.host")} />
                </Field>
                <div className="grid grid-cols-2 gap-4">
                  <Field help="sources.imapPort" label={t("admin.sources.imapPort")} error={errors.imap?.port?.message}>
                    <Input inputMode="numeric" {...form.register("imap.port")} />
                  </Field>
                  <Field help="sources.imapSecurity" label={t("admin.sources.imapSecurity")} error={errors.imap?.security?.message}>
                    <Select {...form.register("imap.security")}>
                      <option value="Tls">{t("admin.sources.securities.Tls")}</option>
                      <option value="StartTls">{t("admin.sources.securities.StartTls")}</option>
                    </Select>
                  </Field>
                </div>
                <Field help="sources.imapUsername" label={t("admin.sources.imapUsername")} error={errors.imap?.username?.message} hint={t("admin.sources.imapUsernameHint")}>
                  <Input autoComplete="off" {...form.register("imap.username")} />
                </Field>
                <Field help="sources.imapPassword" label={t("admin.sources.imapPassword")} error={errors.imap?.password?.message}
                  hint={editing ? t("admin.sources.keepHint") : t("admin.sources.imapPasswordHint")}>
                  <Input type="password" autoComplete="new-password" {...form.register("imap.password")} />
                </Field>
              </div>
              <Field help="sources.certificatePin" label={t("admin.sources.certificatePin")} error={errors.imap?.certificatePin?.message} hint={t("admin.sources.certificatePinHint")}>
                <Input autoComplete="off" className="font-mono text-xs" {...form.register("imap.certificatePin")} />
              </Field>
            </fieldset>
          )}
          {kind !== "Imap" && (
          <fieldset className="flex flex-col gap-4 rounded-md border border-border p-4">
            <legend className="flex items-center gap-1 px-1 text-sm font-medium">
              {kind === "Gmail" ? t("admin.sources.googleCredentials") : t("admin.sources.credentials")}{" "}
              {kind === "Gmail" ? (
                <HelpButton topic="sources.googleCredentials" label={t("admin.sources.googleCredentials")} />
              ) : (
                <HelpButton topic="sources.credentials" label={t("admin.sources.credentials")} />
              )}
            </legend>
            <p className="text-xs text-muted-foreground">{kind === "Gmail" ? t("admin.sources.googleCredentialsHint") : t("admin.sources.credentialsHint")}</p>
            {editing && (
              <label className="flex items-center gap-2 text-sm">
                <input type="checkbox" checked={changeCredentials} onChange={(e) => setChangeCredentials(e.target.checked)} />
                {t("admin.sources.changeCredentials")}
                <HelpButton topic="sources.changeCredentials" label={t("admin.sources.changeCredentials")} />
              </label>
            )}
            {changeCredentials && kind === "Gmail" && (
              <>
                <div className="flex flex-wrap items-center gap-4 text-sm" role="radiogroup" aria-label={t("admin.sources.gmailMethod")} data-help-scope>
                  <HelpButton topic="sources.gmailMethod" label={t("admin.sources.gmailMethod")} />
                  <label className="flex items-center gap-2">
                    <input type="radio" checked={gmailMethod === "ServiceAccount"} onChange={() => setGmailMethod("ServiceAccount")} />
                    {t("admin.sources.useServiceAccount")}
                  </label>
                  <label className="flex items-center gap-2">
                    <input type="radio" checked={gmailMethod === "OAuthConsent"} onChange={() => setGmailMethod("OAuthConsent")} />
                    {t("admin.sources.useConsent")}
                  </label>
                </div>
                {gmailMethod === "ServiceAccount" ? (
                  <Field help="sources.serviceAccountKey" label={t("admin.sources.serviceAccountKey")} error={errors.gmail?.serviceAccountJson?.message}
                    hint={editing ? t("admin.sources.keepHint") : t("admin.sources.serviceAccountKeyHint")}>
                    <Input
                      type="file"
                      accept=".json,application/json"
                      onChange={async (e) => {
                        const file = e.target.files?.[0];
                        if (!file) return form.setValue("gmail.serviceAccountJson", "");
                        if (file.size > 16 * 1024) return form.setError("gmail.serviceAccountJson", { message: t("admin.sources.keyTooLarge") });
                        form.clearErrors("gmail.serviceAccountJson");
                        form.setValue("gmail.serviceAccountJson", await file.text());
                      }}
                    />
                  </Field>
                ) : (
                  <div className="grid gap-4 sm:grid-cols-2">
                    <Field help="sources.oauthClientId" label={t("admin.sources.oauthClientId")} error={errors.gmail?.clientId?.message}>
                      <Input autoComplete="off" {...form.register("gmail.clientId")} />
                    </Field>
                    <Field help="sources.oauthClientSecret" label={t("admin.sources.oauthClientSecret")} error={errors.gmail?.clientSecret?.message}
                      hint={editing ? t("admin.sources.keepHint") : t("admin.sources.oauthClientSecretHint")}>
                      <Input type="password" autoComplete="new-password" {...form.register("gmail.clientSecret")} />
                    </Field>
                  </div>
                )}
              </>
            )}
            {changeCredentials && kind === "Graph" && (
              <>
                <div className="grid gap-4 sm:grid-cols-2">
                  <Field help="sources.tenantId" label={t("admin.sources.tenantId")} error={errors.credentials?.tenantId?.message}>
                    <Input autoComplete="off" {...form.register("credentials.tenantId")} />
                  </Field>
                  <Field help="sources.clientId" label={t("admin.sources.clientId")} error={errors.credentials?.clientId?.message}>
                    <Input autoComplete="off" {...form.register("credentials.clientId")} />
                  </Field>
                </div>
                <div className="flex flex-wrap items-center gap-4 text-sm" role="radiogroup" aria-label={t("admin.sources.credentialType")} data-help-scope>
                  <HelpButton topic="sources.credentialType" label={t("admin.sources.credentialType")} />
                  <label className="flex items-center gap-2">
                    <input type="radio" checked={credentialType === "certificate"} onChange={() => setCredentialType("certificate")} />
                    {t("admin.sources.useCertificate")}
                  </label>
                  <label className="flex items-center gap-2">
                    <input type="radio" checked={credentialType === "secret"} onChange={() => setCredentialType("secret")} />
                    {t("admin.sources.useSecret")}
                  </label>
                </div>
                {credentialType === "certificate" ? (
                  <div className="grid gap-4 sm:grid-cols-2">
                    <Field help="sources.certificate"
                      label={t("admin.sources.certificate")}
                      error={errors.credentials?.certificatePfxBase64?.message}
                      hint={editing ? t("admin.sources.keepHint") : t("admin.sources.certificateHint")}
                    >
                      <Input
                        type="file"
                        accept=".pfx,.p12,application/x-pkcs12"
                        onChange={async (e) => {
                          const file = e.target.files?.[0];
                          if (!file) return form.setValue("credentials.certificatePfxBase64", "");
                          if (file.size > 48 * 1024) return form.setError("credentials.certificatePfxBase64", { message: t("admin.sources.certificateTooLarge") });
                          form.clearErrors("credentials.certificatePfxBase64");
                          form.setValue("credentials.certificatePfxBase64", await fileToBase64(file));
                        }}
                      />
                    </Field>
                    <Field help="sources.certificatePassword" label={t("admin.sources.certificatePassword")} error={errors.credentials?.certificatePassword?.message}>
                      <Input type="password" autoComplete="new-password" {...form.register("credentials.certificatePassword")} />
                    </Field>
                  </div>
                ) : (
                  <Field help="sources.clientSecret"
                    label={t("admin.sources.clientSecret")}
                    error={errors.credentials?.clientSecret?.message}
                    hint={editing ? t("admin.sources.keepHint") : t("admin.sources.secretHint")}
                  >
                    <Input type="password" autoComplete="new-password" {...form.register("credentials.clientSecret")} />
                  </Field>
                )}
              </>
            )}
          </fieldset>
          )}
          {editing && <p className="text-xs text-muted-foreground">{t("admin.sources.retestNote")}</p>}
          {formError && <Alert>{formError}</Alert>}
          <div className="flex gap-2">
            <Button type="submit" disabled={save.isPending}>
              {t("common.save")}
            </Button>
            <Button variant="outline" onClick={onDone}>
              {t("common.cancel")}
            </Button>
          </div>
        </form>
      </CardContent>
    </Card>
  );
}
