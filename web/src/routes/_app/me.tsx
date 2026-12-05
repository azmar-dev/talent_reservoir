import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { formatDistanceToNow } from "date-fns";
import { useState, type ReactNode } from "react";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { useMe } from "@/api/auth";
import { addPasskey, passkeysQuery, removePasskey, renamePasskey, type Passkey } from "@/api/passkeys";
import { api, call, type Schemas } from "@/api/client";
import { AuthenticatorSetup, RecoveryCodes } from "@/components/authenticator-setup";
import { Field } from "@/components/field";
import { isCancelled, useStepUp } from "@/components/step-up";
import { useTheme } from "@/components/theme-provider";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { HelpButton } from "@/help/help-button";
import { Input, Select } from "@/components/ui/input";
import { applyServerErrors, formatDateTime, timeZones } from "@/lib/forms";
import { PasskeyCancelled, passkeysSupported } from "@/lib/webauthn";

export const Route = createFileRoute("/_app/me")({ component: ProfilePage });

const accountQuery = { queryKey: ["account"], queryFn: () => call(() => api.GET("/api/account")) };

function Section({ title, help, children }: { title: string; help: string; children: ReactNode }) {
  return (
    <Card data-help-scope>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
          {title} <HelpButton topic={help} label={title} />
        </CardTitle>
      </CardHeader>
      <CardContent>{children}</CardContent>
    </Card>
  );
}

function ProfilePage() {
  const { t } = useTranslation();
  const account = useQuery(accountQuery);
  return (
    <div className="flex flex-col gap-6">
      <h1 className="text-2xl font-semibold">{t("me.title")}</h1>
      {account.isError && <Alert>{account.error.message}</Alert>}
      {account.data && (
        <div className="grid gap-6 lg:grid-cols-2">
          <ProfileSection account={account.data} />
          <EmailSection account={account.data} />
          <PasswordSection />
          <AuthenticatorSection account={account.data} />
          <PasskeysSection />
          <AppearanceSection />
          <div className="lg:col-span-2">
            <SessionsSection />
          </div>
        </div>
      )}
    </div>
  );
}

function ProfileSection({ account }: { account: Schemas["AccountResponse"] }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);
  const schema = z.object({ displayName: z.string().min(1, t("validation.required")).max(120), phone: z.string().max(32), timeZone: z.string() });
  type Values = z.infer<typeof schema>;
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    values: { displayName: account.displayName, phone: account.phone ?? "", timeZone: account.timeZone },
  });
  const save = useMutation({
    mutationFn: (v: Values) => call(() => api.PUT("/api/account/profile", { body: { displayName: v.displayName, phone: v.phone || null, timeZone: v.timeZone } })),
    onSuccess: async () => {
      setMessage({ ok: true, text: t("me.profile.saved") });
      await queryClient.invalidateQueries({ queryKey: ["account"] });
      await queryClient.invalidateQueries({ queryKey: ["me"] });
    },
    onError: (e) => {
      const text = applyServerErrors(e, form.setError, ["displayName", "phone", "timeZone"]);
      setMessage(text ? { ok: false, text } : null);
    },
  });
  return (
    <Section help="me.profile" title={t("me.profile.title")}>
      <form className="flex flex-col gap-4" noValidate onSubmit={form.handleSubmit((v) => save.mutate(v))}>
        {message && <Alert variant={message.ok ? "success" : "error"}>{message.text}</Alert>}
        <Field help="me.displayName" label={t("common.displayName")} error={form.formState.errors.displayName?.message}>
          <Input autoComplete="name" {...form.register("displayName")} />
        </Field>
        <Field help="me.phone" label={t("me.profile.phone")} error={form.formState.errors.phone?.message}>
          <Input type="tel" autoComplete="tel" {...form.register("phone")} />
        </Field>
        <Field help="me.timeZone" label={t("me.profile.timeZone")} error={form.formState.errors.timeZone?.message}>
          <Select {...form.register("timeZone")}>
            {timeZones.map((tz) => (
              <option key={tz} value={tz}>
                {tz}
              </option>
            ))}
          </Select>
        </Field>
        <Button type="submit" className="self-start" disabled={save.isPending}>
          {save.isPending ? t("common.saving") : t("common.save")}
        </Button>
      </form>
    </Section>
  );
}

function EmailSection({ account }: { account: Schemas["AccountResponse"] }) {
  const { t } = useTranslation();
  const stepUp = useStepUp();
  const [sentTo, setSentTo] = useState<string | null>(null);
  const [formError, setFormError] = useState<string | null>(null);
  const schema = z.object({ newEmail: z.email(t("validation.email")) });
  type Values = z.infer<typeof schema>;
  const form = useForm<Values>({ resolver: zodResolver(schema), defaultValues: { newEmail: "" } });
  const change = useMutation({
    mutationFn: (v: Values) => stepUp(() => call(() => api.POST("/api/account/email", { body: v }))),
    onSuccess: (_, v) => {
      setSentTo(v.newEmail);
      form.reset();
    },
    onError: (e) => {
      if (!isCancelled(e)) setFormError(applyServerErrors(e, form.setError, ["newEmail"]));
    },
  });
  return (
    <Section help="me.email" title={t("me.email.title")}>
      <form
        className="flex flex-col gap-4"
        noValidate
        onSubmit={form.handleSubmit((v) => {
          setFormError(null);
          setSentTo(null);
          change.mutate(v);
        })}
      >
        <p className="text-sm text-muted-foreground">{t("me.email.current", { email: account.email })}</p>
        {sentTo && <Alert variant="success">{t("me.email.sent", { email: sentTo })}</Alert>}
        {formError && <Alert>{formError}</Alert>}
        <Field help="me.newEmail" label={t("me.email.new")} error={form.formState.errors.newEmail?.message}>
          <Input type="email" autoComplete="off" {...form.register("newEmail")} />
        </Field>
        <Button type="submit" className="self-start" disabled={change.isPending}>
          {t("me.email.submit")}
        </Button>
      </form>
    </Section>
  );
}

function PasswordSection() {
  const { t } = useTranslation();
  const stepUp = useStepUp();
  const [done, setDone] = useState(false);
  const [formError, setFormError] = useState<string | null>(null);
  const schema = z
    .object({ currentPassword: z.string().min(1, t("validation.required")), newPassword: z.string().min(12, t("validation.passwordLength")), confirm: z.string() })
    .refine((v) => v.newPassword === v.confirm, { path: ["confirm"], message: t("validation.passwordMatch") });
  type Values = z.infer<typeof schema>;
  const form = useForm<Values>({ resolver: zodResolver(schema), defaultValues: { currentPassword: "", newPassword: "", confirm: "" } });
  const change = useMutation({
    mutationFn: (v: Values) =>
      stepUp(() => call(() => api.POST("/api/account/password", { body: { currentPassword: v.currentPassword, newPassword: v.newPassword } }))),
    onSuccess: () => {
      setDone(true);
      form.reset();
    },
    onError: (e) => {
      if (!isCancelled(e)) setFormError(applyServerErrors(e, form.setError, ["currentPassword", "newPassword"]));
    },
  });
  return (
    <Section help="me.password" title={t("me.password.title")}>
      <form
        className="flex flex-col gap-4"
        noValidate
        onSubmit={form.handleSubmit((v) => {
          setDone(false);
          setFormError(null);
          change.mutate(v);
        })}
      >
        {done && <Alert variant="success">{t("me.password.done")}</Alert>}
        {formError && <Alert>{formError}</Alert>}
        <Field help="me.currentPassword" label={t("me.password.current")} error={form.formState.errors.currentPassword?.message}>
          <Input type="password" autoComplete="current-password" {...form.register("currentPassword")} />
        </Field>
        <Field help="me.newPassword" label={t("me.password.new")} error={form.formState.errors.newPassword?.message} hint={t("validation.passwordLength")}>
          <Input type="password" autoComplete="new-password" {...form.register("newPassword")} />
        </Field>
        <Field help="me.newPassword" label={t("common.confirmPassword")} error={form.formState.errors.confirm?.message}>
          <Input type="password" autoComplete="new-password" {...form.register("confirm")} />
        </Field>
        <Button type="submit" className="self-start" disabled={change.isPending}>
          {t("me.password.submit")}
        </Button>
      </form>
    </Section>
  );
}

function AuthenticatorSection({ account }: { account: Schemas["AccountResponse"] }) {
  const { t } = useTranslation();
  const { data: me } = useMe();
  const stepUp = useStepUp();
  const queryClient = useQueryClient();
  const [setup, setSetup] = useState<Schemas["SetupResponse"] | null>(null);
  const [codes, setCodes] = useState<string[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const onError = (e: Error) => {
    if (!isCancelled(e)) setError(e.message);
  };
  const start = useMutation({
    mutationFn: () => stepUp(() => call(() => api.POST("/api/account/authenticator/start"))),
    onSuccess: setSetup,
    onError,
  });
  const regenerate = useMutation({
    mutationFn: () => stepUp(() => call(() => api.POST("/api/account/recovery-codes"))),
    onSuccess: (r) => setCodes(r.recoveryCodes),
    onError,
  });
  const finish = async () => {
    setCodes(null);
    setSetup(null);
    await queryClient.invalidateQueries({ queryKey: ["account"] });
    await queryClient.invalidateQueries({ queryKey: ["sessions"] });
  };

  return (
    <Section help="me.authenticator" title={t("me.authenticator.title")}>
      {codes ? (
        <RecoveryCodes codes={codes} email={me?.email ?? account.email} onDone={finish} />
      ) : setup ? (
        <div className="flex flex-col gap-3">
          <AuthenticatorSetup
            setup={setup}
            confirm={(code) => stepUp(() => call(() => api.POST("/api/account/authenticator/confirm", { body: { code } })))}
            onConfirmed={setCodes}
          />
          <Button variant="outline" onClick={() => setSetup(null)}>
            {t("common.cancel")}
          </Button>
        </div>
      ) : (
        <div className="flex flex-col gap-4">
          {error && <Alert>{error}</Alert>}
          <p className="text-sm text-muted-foreground">{t("me.authenticator.intro")}</p>
          <Button className="self-start" variant="outline" onClick={() => start.mutate()} disabled={start.isPending}>
            {t("me.authenticator.start")}
          </Button>
          <p className="text-sm">{t("me.authenticator.recoveryLeft", { count: account.recoveryCodesLeft })}</p>
          <div className="flex flex-col items-start gap-1">
            <Button variant="outline" onClick={() => regenerate.mutate()} disabled={regenerate.isPending}>
              {t("me.authenticator.regenerate")}
            </Button>
            <span className="text-xs text-muted-foreground">{t("me.authenticator.regenerateHint")}</span>
          </div>
        </div>
      )}
    </Section>
  );
}

/** Passkeys (ADR 0021): sign in with the device's lock instead of a password, or use one as the second step. */
function PasskeysSection() {
  const { t } = useTranslation();
  const { data: me } = useMe();
  const stepUp = useStepUp();
  const queryClient = useQueryClient();
  const passkeys = useQuery(passkeysQuery);
  const [name, setName] = useState("");
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);
  const supported = passkeysSupported();
  const refresh = () => queryClient.invalidateQueries({ queryKey: ["passkeys"] });
  const onError = (e: Error) => {
    if (isCancelled(e) || e instanceof PasskeyCancelled) return;
    setMessage({ ok: false, text: e.message });
  };
  const add = useMutation({
    mutationFn: () => stepUp(() => addPasskey(name.trim())),
    onSuccess: async () => {
      setName("");
      setMessage({ ok: true, text: t("me.passkeys.added") });
      await refresh();
    },
    onError,
  });
  const remove = useMutation({
    mutationFn: (id: string) => stepUp(() => removePasskey(id)),
    onSuccess: async () => {
      setMessage({ ok: true, text: t("me.passkeys.removed") });
      await refresh();
    },
    onError,
  });
  const list = passkeys.data ?? [];
  return (
    <Section help="me.passkeys" title={t("me.passkeys.title")}>
      <div className="flex flex-col gap-4">
        <p className="text-sm text-muted-foreground">{t("me.passkeys.intro")}</p>
        {message && <Alert variant={message.ok ? "success" : undefined}>{message.text}</Alert>}
        {list.length > 0 && (
          <ul className="flex flex-col divide-y divide-border" data-testid="passkeys">
            {list.map((p) => (
              <PasskeyRow key={p.id} passkey={p} timeZone={me?.timeZone} onRemove={() => remove.mutate(p.id)} removing={remove.isPending} onRenamed={refresh} />
            ))}
          </ul>
        )}
        {supported ? (
          <form
            className="flex flex-col gap-3"
            onSubmit={(e) => {
              e.preventDefault();
              setMessage(null);
              add.mutate();
            }}
          >
            <Field help="me.passkeys" label={t("me.passkeys.name")} hint={t("me.passkeys.nameHint")}>
              <Input value={name} onChange={(e) => setName(e.target.value)} maxLength={60} required />
            </Field>
            <Button className="self-start" type="submit" variant="outline" disabled={add.isPending || name.trim().length === 0}>
              {t("me.passkeys.add")}
            </Button>
          </form>
        ) : (
          <p className="text-sm">{t("me.passkeys.unsupported")}</p>
        )}
      </div>
    </Section>
  );
}

function PasskeyRow({ passkey, timeZone, onRemove, removing, onRenamed }: {
  passkey: Passkey; timeZone?: string; onRemove: () => void; removing: boolean; onRenamed: () => Promise<unknown>;
}) {
  const { t } = useTranslation();
  const [editing, setEditing] = useState(false);
  const [name, setName] = useState(passkey.name);
  const rename = useMutation({
    mutationFn: () => renamePasskey(passkey.id, name.trim()),
    onSuccess: async () => {
      setEditing(false);
      await onRenamed();
    },
  });
  return (
    <li className="flex flex-wrap items-center justify-between gap-2 py-3 text-sm">
      {editing ? (
        <form
          className="flex flex-1 flex-wrap items-end gap-2"
          onSubmit={(e) => {
            e.preventDefault();
            rename.mutate();
          }}
        >
          <Field help="me.passkeys" label={t("me.passkeys.name")} error={rename.error?.message}>
            <Input value={name} onChange={(e) => setName(e.target.value)} maxLength={60} required autoFocus />
          </Field>
          <Button size="sm" type="submit" disabled={rename.isPending || name.trim().length === 0}>
            {t("common.save")}
          </Button>
          <Button size="sm" variant="outline" onClick={() => setEditing(false)}>
            {t("common.cancel")}
          </Button>
        </form>
      ) : (
        <>
          <div className="min-w-0">
            <p className="truncate font-medium">{passkey.name}</p>
            <p className="text-xs text-muted-foreground">
              {t("me.passkeys.created")}: {formatDateTime(passkey.createdAt, timeZone)}
              {passkey.backedUp && <> · {t("me.passkeys.synced")}</>}
            </p>
          </div>
          <div className="flex gap-2">
            <Button size="sm" variant="outline" onClick={() => setEditing(true)}>
              {t("me.passkeys.rename")}
            </Button>
            <Button size="sm" variant="outline" onClick={onRemove} disabled={removing}>
              {t("me.passkeys.remove")}
            </Button>
          </div>
        </>
      )}
    </li>
  );
}

function SessionsSection() {
  const { t } = useTranslation();
  const { data: me } = useMe();
  const queryClient = useQueryClient();
  const sessions = useQuery({ queryKey: ["sessions"], queryFn: () => call(() => api.GET("/api/account/sessions")) });
  const [message, setMessage] = useState<string | null>(null);
  const refresh = () => queryClient.invalidateQueries({ queryKey: ["sessions"] });
  const revoke = useMutation({
    mutationFn: (id: string) => call(() => api.DELETE("/api/account/sessions/{id}", { params: { path: { id } } })),
    onSuccess: refresh,
  });
  const revokeOthers = useMutation({
    mutationFn: () => call(() => api.POST("/api/account/sessions/revoke-others")),
    onSuccess: async (r) => {
      setMessage(t("me.sessions.revokedOthers", { count: r.count }));
      await refresh();
    },
  });
  const list = sessions.data ?? [];
  return (
    <Section help="me.sessions" title={t("me.sessions.title")}>
      <div className="flex flex-col gap-4">
        <p className="text-sm text-muted-foreground">{t("me.sessions.intro")}</p>
        {message && <Alert variant="success">{message}</Alert>}
        <ul className="flex flex-col divide-y divide-border" data-testid="sessions">
          {list.map((s) => (
            <li key={s.id} className="flex flex-wrap items-center justify-between gap-2 py-3 text-sm">
              <div className="min-w-0">
                <p className="truncate font-medium" title={s.userAgent ?? ""}>
                  {describeDevice(s.userAgent)} {s.current && <span className="ms-1 text-xs text-success">· {t("me.sessions.current")}</span>}
                </p>
                <p className="text-xs text-muted-foreground">
                  {t("me.sessions.ip")}: {s.ip ?? "—"} · {t("me.sessions.started")}: {formatDateTime(s.createdAt, me?.timeZone)} · {t("me.sessions.lastSeen")}:{" "}
                  {formatDistanceToNow(new Date(s.lastSeenAt), { addSuffix: true })}
                </p>
              </div>
              {!s.current && (
                <Button size="sm" variant="outline" onClick={() => revoke.mutate(s.id)} disabled={revoke.isPending}>
                  {t("me.sessions.revoke")}
                </Button>
              )}
            </li>
          ))}
        </ul>
        <Button className="self-start" variant="outline" onClick={() => revokeOthers.mutate()} disabled={revokeOthers.isPending || list.length < 2}>
          {t("me.sessions.revokeOthers")}
        </Button>
      </div>
    </Section>
  );
}

/** A readable device name from the user agent (display only). */
function describeDevice(ua: string | null | undefined): string {
  if (!ua) return "Unknown device";
  const browser = /Edg\//.test(ua) ? "Edge" : /Firefox\//.test(ua) ? "Firefox" : /Chrome\//.test(ua) ? "Chrome" : /Safari\//.test(ua) ? "Safari" : "Browser";
  const os = /Windows/.test(ua) ? "Windows" : /Android/.test(ua) ? "Android" : /iPhone|iPad/.test(ua) ? "iOS" : /Mac OS X/.test(ua) ? "macOS" : /Linux/.test(ua) ? "Linux" : "";
  return os ? `${browser} on ${os}` : browser;
}

/** Light or dark for this browser; by default the organization's choice applies (ADR 0007). */
function AppearanceSection() {
  const { t } = useTranslation();
  const { preference, setPreference, branding } = useTheme();
  const orgMode = branding?.defaultMode ?? "light";
  const options = [
    { value: null, label: t("me.appearance.organization", { mode: t(`admin.org.modes.${orgMode}`) }) },
    { value: "light", label: t("me.appearance.light") },
    { value: "dark", label: t("me.appearance.dark") },
    { value: "system", label: t("me.appearance.system") },
  ] as const;
  return (
    <Section help="me.appearance" title={t("me.appearance.title")}>
      <fieldset className="flex flex-col gap-2">
        <legend className="mb-2 text-sm text-muted-foreground">{t("me.appearance.intro")}</legend>
        {options.map((o) => (
          <label key={o.value ?? "org"} className="flex items-center gap-2 text-sm">
            <input type="radio" name="appearance" className="accent-primary" checked={preference === o.value} onChange={() => setPreference(o.value)} />
            {o.label}
          </label>
        ))}
      </fieldset>
    </Section>
  );
}
