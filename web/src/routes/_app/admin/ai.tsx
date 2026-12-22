import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import {
  AI_DATA_POLICIES,
  AI_PROVIDER_KINDS,
  aiOverviewQuery,
  budgetUsed,
  DEFAULT_BASE_URL,
  formatUsd,
  routesBody,
  testVariant,
  type AiOverview,
  type AiProvider,
  type AiProviderKind,
  type SpendRow,
} from "@/api/ai";
import { api, call } from "@/api/client";
import { Field } from "@/components/field";
import { HelpButton } from "@/help/help-button";
import { isCancelled, useStepUp } from "@/components/step-up";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input, Select, Textarea } from "@/components/ui/input";
import { Table, Td, Th } from "@/components/ui/table";
import { applyServerErrors, formatDateTime } from "@/lib/forms";

export const Route = createFileRoute("/_app/admin/ai")({ component: AiPage });

function useRefresh() {
  const queryClient = useQueryClient();
  return () => queryClient.invalidateQueries({ queryKey: ["admin", "ai"] });
}

function AiPage() {
  const { t } = useTranslation();
  const overview = useQuery(aiOverviewQuery());
  const [adding, setAdding] = useState(false);
  const data = overview.data;

  return (
    <div className="flex flex-col gap-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-2xl font-semibold">{t("admin.ai.title")}</h1>
          <p className="text-sm text-muted-foreground">{t("admin.ai.intro")}</p>
        </div>
        {!adding && <Button onClick={() => setAdding(true)}>{t("admin.ai.add")}</Button>}
      </div>
      {overview.isError && <Alert>{overview.error.message}</Alert>}
      {data && data.routes.length === 0 && <Alert>{t("admin.ai.noRoutes")}</Alert>}
      {adding && <ProviderForm onDone={() => setAdding(false)} />}
      {data?.providers.length === 0 && !adding && <p className="text-sm text-muted-foreground">{t("admin.ai.none")}</p>}
      {data?.providers.map((p) => <ProviderCard key={p.id} provider={p} />)}
      {data && data.providers.length > 0 && <Routing data={data} />}
      {data && <Budget data={data} />}
      {data && <Spend data={data} />}
    </div>
  );
}

function ProviderCard({ provider: p }: { provider: AiProvider }) {
  const { t } = useTranslation();
  const refresh = useRefresh();
  const [editing, setEditing] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const stepUp = useStepUp();
  const test = useMutation({
    mutationFn: () => call(() => api.POST("/api/admin/ai/providers/{id}/test", { params: { path: { id: p.id } } })),
    onSuccess: () => void refresh(),
    onError: (e) => setError(e.message),
  });
  // Refused (with the reason) while a route still uses it.
  const remove = useMutation({
    mutationFn: () => stepUp(() => call(() => api.DELETE("/api/admin/ai/providers/{id}", { params: { path: { id: p.id } } }))),
    onSuccess: () => void refresh(),
    onError: (e) => {
      if (!isCancelled(e)) setError(e.message);
    },
  });

  if (editing) return <ProviderForm provider={p} onDone={() => setEditing(false)} />;
  return (
    <Card data-testid="ai-provider">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle>{p.key}</CardTitle>
            <p className="text-sm text-muted-foreground">
              {t(`admin.ai.kind.${p.kind}`)} · {p.model} · {p.baseUrl}
            </p>
          </div>
          <div className="flex flex-wrap items-center gap-2">
            <HelpButton topic="ai.status" label={t("admin.ai.statusLabel")} />
            <Badge variant={p.dataPolicy === "NoTraining" ? "healthy" : "degraded"}>{t(`admin.ai.policy.${p.dataPolicy}`)}</Badge>
            {!p.enabled && <Badge variant="neutral">{t("admin.ai.disabled")}</Badge>}
            <Badge variant={testVariant(p.testStatus)}>{t(`admin.ai.test.${p.testStatus}`)}</Badge>
          </div>
        </div>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {error && <Alert>{error}</Alert>}
        {p.testMessage && <p className="text-sm text-muted-foreground">{p.testMessage}</p>}
        <p className="text-sm text-muted-foreground">
          {t("admin.ai.limits", { rpm: p.rpm, tpm: p.tpm })} · {t("admin.ai.costs", { input: formatUsd(p.costInPer1M), output: formatUsd(p.costOutPer1M) })}
          {p.testedAt && <> · {t("admin.ai.testedAt", { at: formatDateTime(p.testedAt) })}</>}
        </p>
        <div className="flex flex-wrap items-center gap-2">
          <HelpButton topic="ai.test" label={t("admin.ai.testButton")} />
          <Button size="sm" variant="outline" disabled={test.isPending || p.testStatus === "Requested"} onClick={() => test.mutate()}>
            {t("admin.ai.testButton")}
          </Button>
          <Button size="sm" variant="outline" onClick={() => setEditing(true)}>
            {t("admin.ai.edit")}
          </Button>
          <Button
            size="sm"
            variant="ghost"
            className="text-danger"
            disabled={remove.isPending}
            data-testid="ai-provider-delete"
            onClick={() => {
              setError(null);
              if (window.confirm(t("admin.ai.confirmDelete", { key: p.key }))) remove.mutate();
            }}
          >
            {t("admin.ai.delete")}
          </Button>
          <HelpButton topic="ai.delete" label={t("admin.ai.delete")} />
        </div>
      </CardContent>
    </Card>
  );
}

/** Shown as the placeholder: a typical setting for each kind. */
const EXTRA_EXAMPLE: Record<AiProviderKind, string> = {
  OpenAiCompatible: '{ "max_tokens": 8192, "chat_template_kwargs": { "enable_thinking": false } }',
  Gemini: '{ "thinkingConfig": { "thinkingBudget": 0 } }',
};

function ProviderForm({ provider, onDone }: { provider?: AiProvider; onDone: () => void }) {
  const { t } = useTranslation();
  const stepUp = useStepUp();
  const refresh = useRefresh();
  const editing = provider !== undefined;
  const [formError, setFormError] = useState<string | null>(null);
  const money = z.coerce.number<string>().min(0).max(1000);
  const schema = z.object({
    key: z.string().trim().regex(/^[A-Za-z0-9][A-Za-z0-9_-]{0,39}$/, t("admin.ai.keyInvalid")),
    kind: z.enum(["Gemini", "OpenAiCompatible"]),
    // http:// is allowed for a server the server owner lists (ADR 0030); the API decides and explains.
    baseUrl: z.string().trim().regex(/^https?:\/\/[^\s?#@]+$/, t("admin.ai.urlInvalid")),
    model: z.string().trim().min(1, t("validation.required")).max(100),
    apiKey: z.string().max(512),
    dataPolicy: z.enum(["TrainingAllowed", "NoTraining"]),
    rpm: z.coerce.number<string>().int().min(1).max(100_000),
    tpm: z.coerce.number<string>().int().min(1000).max(100_000_000),
    costInPer1M: money,
    costOutPer1M: money,
    enabled: z.boolean(),
    supportsPattern: z.boolean(),
    supportsLengthLimits: z.boolean(),
    useBatchForBacklog: z.boolean(),
    extraRequestJson: z.string().max(2000).refine((v) => {
      if (!v.trim()) return true;
      try {
        const parsed: unknown = JSON.parse(v);
        return typeof parsed === "object" && parsed !== null && !Array.isArray(parsed);
      } catch {
        return false;
      }
    }, t("admin.ai.extraInvalid")),
  });
  type Values = z.input<typeof schema>;
  type Output = z.output<typeof schema>;
  const form = useForm<Values, unknown, Output>({
    resolver: zodResolver(schema),
    defaultValues: {
      key: provider?.key ?? "",
      kind: (provider?.kind ?? "Gemini") as AiProviderKind,
      baseUrl: provider?.baseUrl ?? DEFAULT_BASE_URL.Gemini,
      model: provider?.model ?? "",
      apiKey: "",
      dataPolicy: provider?.dataPolicy ?? "TrainingAllowed",
      rpm: String(provider?.rpm ?? 60),
      tpm: String(provider?.tpm ?? 1_000_000),
      costInPer1M: String(provider?.costInPer1M ?? 0),
      costOutPer1M: String(provider?.costOutPer1M ?? 0),
      enabled: provider?.enabled ?? true,
      supportsPattern: provider?.supportsPattern ?? false,
      supportsLengthLimits: provider?.supportsLengthLimits ?? true,
      useBatchForBacklog: provider?.useBatchForBacklog ?? false,
      extraRequestJson: provider?.extraRequestJson ? JSON.stringify(JSON.parse(provider.extraRequestJson), null, 2) : "",
    },
  });
  const errors = form.formState.errors;
  const save = useMutation({
    mutationFn: (v: Output) => {
      if (!editing && !v.apiKey) throw new Error(t("admin.ai.apiKeyRequired"));
      const body = { ...v, apiKey: v.apiKey || null, extraRequestJson: v.extraRequestJson.trim() || null };
      return stepUp(() =>
        editing
          ? call(() => api.PUT("/api/admin/ai/providers/{id}", { params: { path: { id: provider.id } }, body }))
          : call(() => api.POST("/api/admin/ai/providers", { body })),
      );
    },
    onSuccess: () => {
      void refresh();
      onDone();
    },
    onError: (e) => {
      if (isCancelled(e)) return;
      setFormError(applyServerErrors(e, form.setError, ["key", "kind", "baseUrl", "model", "apiKey", "dataPolicy", "rpm", "tpm", "costInPer1M", "costOutPer1M", "extraRequestJson"]));
    },
  });

  return (
    <Card>
      <CardHeader>
        <CardTitle>{editing ? t("admin.ai.editTitle") : t("admin.ai.addTitle")}</CardTitle>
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
          {formError && <Alert>{formError}</Alert>}
          <div className="grid gap-4 sm:grid-cols-2">
            <Field help="ai.key" label={t("admin.ai.key")} error={errors.key?.message} hint={t("admin.ai.keyHint")}>
              <Input {...form.register("key")} />
            </Field>
            <Field help="ai.kind" label={t("admin.ai.kindLabel")}>
              <Select
                {...form.register("kind", {
                  onChange: (e: { target: { value: AiProviderKind } }) => {
                    if (!editing) form.setValue("baseUrl", DEFAULT_BASE_URL[e.target.value]);
                  },
                })}
              >
                {AI_PROVIDER_KINDS.map((k) => (
                  <option key={k} value={k}>
                    {t(`admin.ai.kind.${k}`)}
                  </option>
                ))}
              </Select>
            </Field>
            <Field help="ai.baseUrl" label={t("admin.ai.baseUrl")} error={errors.baseUrl?.message}>
              <Input {...form.register("baseUrl")} />
            </Field>
            <Field help="ai.model" label={t("admin.ai.model")} error={errors.model?.message}>
              <Input {...form.register("model")} />
            </Field>
            <Field help="ai.apiKey" label={t("admin.ai.apiKey")} error={errors.apiKey?.message} hint={editing ? t("admin.ai.apiKeyKeep") : undefined}>
              <Input type="password" autoComplete="off" {...form.register("apiKey")} />
            </Field>
            <Field help="ai.dataPolicy" label={t("admin.ai.policyLabel")} hint={t("admin.ai.policyHint")}>
              <Select {...form.register("dataPolicy")}>
                {AI_DATA_POLICIES.map((p) => (
                  <option key={p} value={p}>
                    {t(`admin.ai.policy.${p}`)}
                  </option>
                ))}
              </Select>
            </Field>
            <Field help="ai.rpm" label={t("admin.ai.rpm")} error={errors.rpm?.message}>
              <Input inputMode="numeric" {...form.register("rpm")} />
            </Field>
            <Field help="ai.tpm" label={t("admin.ai.tpm")} error={errors.tpm?.message}>
              <Input inputMode="numeric" {...form.register("tpm")} />
            </Field>
            <Field help="ai.costIn" label={t("admin.ai.costIn")} error={errors.costInPer1M?.message}>
              <Input inputMode="decimal" {...form.register("costInPer1M")} />
            </Field>
            <Field help="ai.costOut" label={t("admin.ai.costOut")} error={errors.costOutPer1M?.message}>
              <Input inputMode="decimal" {...form.register("costOutPer1M")} />
            </Field>
          </div>
          <Field help="ai.extra" label={t("admin.ai.extra")} error={errors.extraRequestJson?.message} hint={t("admin.ai.extraHint")}>
            <Textarea rows={4} spellCheck={false} className="font-mono text-xs" placeholder={EXTRA_EXAMPLE[form.watch("kind")]} {...form.register("extraRequestJson")} />
          </Field>
          <div className="flex flex-col gap-2 text-sm">
            <label className="flex items-center gap-2">
              <input type="checkbox" {...form.register("enabled")} /> {t("admin.ai.enabled")}
              <HelpButton topic="ai.enabled" label={t("admin.ai.enabled")} />
            </label>
            <label className="flex items-center gap-2">
              <input type="checkbox" {...form.register("supportsLengthLimits")} /> {t("admin.ai.supportsLengthLimits")}
              <HelpButton topic="ai.supportsLengthLimits" label={t("admin.ai.supportsLengthLimits")} />
            </label>
            <label className="flex items-center gap-2">
              <input type="checkbox" {...form.register("supportsPattern")} /> {t("admin.ai.supportsPattern")}
              <HelpButton topic="ai.supportsPattern" label={t("admin.ai.supportsPattern")} />
            </label>
            {form.watch("kind") === "Gemini" && (
              <label className="flex items-center gap-2">
                <input type="checkbox" {...form.register("useBatchForBacklog")} /> {t("admin.ai.useBatchForBacklog")}
              <HelpButton topic="ai.batch" label={t("admin.ai.useBatchForBacklog")} />
              </label>
            )}
          </div>
          <div className="flex gap-2">
            <Button type="submit" disabled={save.isPending}>
              {t("admin.ai.save")}
            </Button>
            <Button type="button" variant="outline" onClick={onDone}>
              {t("admin.ai.cancel")}
            </Button>
          </div>
        </form>
      </CardContent>
    </Card>
  );
}

function Routing({ data }: { data: AiOverview }) {
  const { t } = useTranslation();
  const stepUp = useStepUp();
  const refresh = useRefresh();
  const [notice, setNotice] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [choice, setChoice] = useState(() =>
    Object.fromEntries(
      data.purposes.map((purpose) => {
        const r = data.routes.find((x) => x.purpose === purpose);
        return [purpose, { providerId: r?.providerId ?? "", fallbackProviderId: r?.fallbackProviderId ?? "" }];
      }),
    ),
  );
  const save = useMutation({
    mutationFn: () => stepUp(() => call(() => api.PUT("/api/admin/ai/routes", { body: { routes: routesBody(choice) } }))),
    onSuccess: () => {
      setNotice(t("admin.ai.saved"));
      void refresh();
    },
    onError: (e) => !isCancelled(e) && setError(e.message),
  });
  const set = (purpose: string, field: "providerId" | "fallbackProviderId", value: string) => {
    setNotice(null);
    setChoice((c) => ({ ...c, [purpose]: { providerId: "", fallbackProviderId: "", ...c[purpose], [field]: value } }));
  };

  return (
    <Card data-help-scope>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
          {t("admin.ai.routingTitle")} <HelpButton topic="ai.routing" label={t("admin.ai.routingTitle")} />
        </CardTitle>
        <p className="text-sm text-muted-foreground">{t("admin.ai.routingIntro")}</p>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {error && <Alert>{error}</Alert>}
        <Table>
          <thead>
            <tr>
              <Th>{t("admin.ai.purposeCol")}</Th>
              <Th>{t("admin.ai.providerCol")}</Th>
              <Th>{t("admin.ai.fallbackCol")}</Th>
            </tr>
          </thead>
          <tbody>
            {data.purposes.map((purpose) => (
              <tr key={purpose} data-testid="ai-route">
                <Td>{t(`admin.ai.purpose.${purpose}`, { defaultValue: purpose })}</Td>
                <Td>
                  <Select aria-label={t("admin.ai.providerFor", { purpose })} value={choice[purpose]?.providerId ?? ""} onChange={(e) => set(purpose, "providerId", e.target.value)}>
                    <option value="">{t("admin.ai.noProvider")}</option>
                    {data.providers.map((p) => (
                      <option key={p.id} value={p.id}>
                        {p.key}
                      </option>
                    ))}
                  </Select>
                </Td>
                <Td>
                  <Select
                    aria-label={t("admin.ai.fallbackFor", { purpose })}
                    value={choice[purpose]?.fallbackProviderId ?? ""}
                    disabled={!choice[purpose]?.providerId}
                    onChange={(e) => set(purpose, "fallbackProviderId", e.target.value)}
                  >
                    <option value="">{t("admin.ai.noFallback")}</option>
                    {data.providers
                      .filter((p) => p.id !== choice[purpose]?.providerId)
                      .map((p) => (
                        <option key={p.id} value={p.id}>
                          {p.key}
                        </option>
                      ))}
                  </Select>
                </Td>
              </tr>
            ))}
          </tbody>
        </Table>
        <div className="flex items-center gap-3">
          <Button disabled={save.isPending} onClick={() => save.mutate()}>
            {t("admin.ai.saveRouting")}
          </Button>
          {notice && (
            <span className="text-sm" role="status">
              {notice}
            </span>
          )}
        </div>
      </CardContent>
    </Card>
  );
}

function Budget({ data }: { data: AiOverview }) {
  const { t } = useTranslation();
  const refresh = useRefresh();
  const [budget, setBudget] = useState(data.settings.monthlyBudgetUsd === null ? "" : String(data.settings.monthlyBudgetUsd));
  const [strict, setStrict] = useState(data.settings.strictRedaction);
  const [notice, setNotice] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const used = budgetUsed(data.spentThisMonthUsd, data.settings.monthlyBudgetUsd);
  const stepUp = useStepUp();
  const save = useMutation({
    mutationFn: () => {
      const value = budget.trim() === "" ? null : Number(budget);
      if (value !== null && (Number.isNaN(value) || value < 0)) throw new Error(t("admin.ai.budgetInvalid"));
      // Turning strict redaction off asks to confirm identity (it sends more to providers that may train on data).
      return stepUp(() => call(() => api.PUT("/api/admin/ai/settings", { body: { monthlyBudgetUsd: value, strictRedaction: strict } })));
    },
    onSuccess: () => {
      setError(null);
      setNotice(t("admin.ai.saved"));
      void refresh();
    },
    onError: (e) => !isCancelled(e) && setError(e.message),
  });

  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
          {t("admin.ai.budgetTitle")} <HelpButton topic="ai.budget" label={t("admin.ai.budgetTitle")} />
        </CardTitle>
        <p className="text-sm text-muted-foreground">{t("admin.ai.budgetIntro")}</p>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        {error && <Alert>{error}</Alert>}
        {used !== null && used >= 100 && <Alert>{t("admin.ai.budgetReached")}</Alert>}
        <div className="grid gap-4 sm:grid-cols-2">
          <Field help="ai.budget" label={t("admin.ai.budgetLabel")} hint={t("admin.ai.budgetHint")}>
            <Input inputMode="decimal" value={budget} onChange={(e) => setBudget(e.target.value)} />
          </Field>
        </div>
        <label className="flex items-start gap-2 text-sm">
          <input type="checkbox" className="mt-1" checked={strict} onChange={(e) => setStrict(e.target.checked)} />
          <span>
            {t("admin.ai.strict")} <HelpButton topic="ai.strict" label={t("admin.ai.strict")} />
            <span className="block text-muted-foreground">{t("admin.ai.strictHint")}</span>
          </span>
        </label>
        <div className="flex items-center gap-3">
          <Button disabled={save.isPending} onClick={() => save.mutate()}>
            {t("admin.ai.save")}
          </Button>
          {notice && (
            <span className="text-sm" role="status">
              {notice}
            </span>
          )}
        </div>
      </CardContent>
    </Card>
  );
}

function Spend({ data }: { data: AiOverview }) {
  const { t } = useTranslation();
  const used = budgetUsed(data.spentThisMonthUsd, data.settings.monthlyBudgetUsd);
  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
          {t("admin.ai.spendTitle")} <HelpButton topic="ai.spend" label={t("admin.ai.spendTitle")} />
        </CardTitle>
        <p className="text-sm text-muted-foreground" data-testid="ai-spend">
          {t("admin.ai.spendMonth", { amount: formatUsd(data.spentThisMonthUsd) })} · {t("admin.ai.spendToday", { amount: formatUsd(data.spentTodayUsd) })}
          {used !== null && <> · {t("admin.ai.budgetUsed", { percent: used })}</>}
        </p>
      </CardHeader>
      <CardContent className="flex flex-col gap-6">
        <SpendTable title={t("admin.ai.byPurpose")} rows={data.byPurpose} label={(k) => t(`admin.ai.purpose.${k}`, { defaultValue: k })} />
        <SpendTable title={t("admin.ai.byProvider")} rows={data.byProvider} label={(k) => k} />
        <SpendTable title={t("admin.ai.byDay")} rows={[...data.byDay].reverse()} label={(k) => k} />
      </CardContent>
    </Card>
  );
}

function SpendTable({ title, rows, label }: { title: string; rows: SpendRow[]; label: (key: string) => string }) {
  const { t } = useTranslation();
  return (
    <section className="flex flex-col gap-2">
      <h3 className="text-sm font-medium">{title}</h3>
      {rows.length === 0 ? (
        <p className="text-sm text-muted-foreground">{t("admin.ai.noSpend")}</p>
      ) : (
        <Table>
          <thead>
            <tr>
              <Th />
              <Th className="text-right">{t("admin.ai.calls")}</Th>
              <Th className="text-right">{t("admin.ai.invalid")}</Th>
              <Th className="text-right">{t("admin.ai.tokensIn")}</Th>
              <Th className="text-right">{t("admin.ai.tokensOut")}</Th>
              <Th className="text-right">{t("admin.ai.cost")}</Th>
            </tr>
          </thead>
          <tbody>
            {rows.map((r) => (
              <tr key={r.key}>
                <Td>{label(r.key)}</Td>
                <Td className="text-right tabular-nums">{r.calls}</Td>
                <Td className="text-right tabular-nums">{r.invalid}</Td>
                <Td className="text-right tabular-nums">{Number(r.inputTokens).toLocaleString()}</Td>
                <Td className="text-right tabular-nums">{Number(r.outputTokens).toLocaleString()}</Td>
                <Td className="text-right tabular-nums">{formatUsd(r.costUsd)}</Td>
              </tr>
            ))}
          </tbody>
        </Table>
      )}
    </section>
  );
}
