import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { Plus } from "lucide-react";
import { useState } from "react";
import { useForm, useWatch, type UseFormReturn } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { api, call } from "@/api/client";
import type { CompanyView } from "@/api/companies";
import { Field } from "@/components/field";
import { LogoSlot } from "@/components/logo-slot";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Table, Td, Th } from "@/components/ui/table";
import { HelpButton } from "@/help/help-button";
import { applyServerErrors } from "@/lib/forms";
import { isHex } from "@/lib/theme";

export const Route = createFileRoute("/_app/admin/companies")({ component: CompaniesPage });

const LIST_KEY = ["admin", "companies"] as const;
const FIELDS = ["name", "jobCodePrefix", "displayName", "careersEmail", "primaryColor", "accentColor"] as const;
const LOGO_SLOTS = ["logo-light", "logo-dark"] as const;

/**
 * The companies inside the group (ADR 0026): each has its own Job ID prefix and, optionally, its own name on
 * posts, colours, careers email and logos. What a company leaves empty comes from the group (Organization page).
 */
function CompaniesPage() {
  const { t } = useTranslation();
  const companies = useQuery({ queryKey: LIST_KEY, queryFn: () => call(() => api.GET("/api/admin/companies")) });
  // null: nothing open; "new": the create form; otherwise the id being edited.
  const [open, setOpen] = useState<string | null>(null);
  const editing = companies.data?.find((c) => c.id === open);

  return (
    <div className="flex flex-col gap-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="flex items-center gap-1 text-2xl font-semibold">
          {t("admin.companies.title")} <HelpButton topic="companies.overview" label={t("admin.companies.title")} />
        </h1>
        <Button onClick={() => setOpen("new")} disabled={open === "new"}>
          <Plus className="size-4" aria-hidden /> {t("admin.companies.new")}
        </Button>
      </div>
      <p className="max-w-3xl text-sm text-muted-foreground">{t("admin.companies.intro")}</p>
      {companies.isError && <Alert>{companies.error.message}</Alert>}

      {open === "new" && <CompanyForm key="new" onDone={(id) => setOpen(id)} onCancel={() => setOpen(null)} />}

      <Card>
        <CardContent className="pt-5">
          {companies.isPending ? (
            <p className="text-sm text-muted-foreground">{t("common.loading")}</p>
          ) : companies.data?.length === 0 ? (
            <p className="text-sm text-muted-foreground">{t("admin.companies.empty")}</p>
          ) : (
            <Table data-testid="companies-table">
              <thead>
                <tr>
                  <Th>{t("admin.companies.fields.name")}</Th>
                  <Th>{t("admin.companies.fields.jobCodePrefix")}</Th>
                  <Th>{t("admin.companies.jobs")}</Th>
                  <Th>{t("admin.companies.status")}</Th>
                  <Th>
                    <span className="sr-only">{t("common.edit")}</span>
                  </Th>
                </tr>
              </thead>
              <tbody>
                {(companies.data ?? []).map((c) => (
                  <tr key={c.id}>
                    <Td className="font-medium">{c.name}</Td>
                    <Td className="font-mono text-xs">{c.jobCodePrefix}</Td>
                    <Td>{c.jobs}</Td>
                    <Td>{c.archived ? <Badge variant="neutral">{t("admin.companies.archived")}</Badge> : <Badge variant="healthy">{t("admin.companies.active")}</Badge>}</Td>
                    <Td className="text-end">
                      <Button size="sm" variant="outline" onClick={() => setOpen(c.id)} disabled={open === c.id}>
                        {t("common.edit")}
                      </Button>
                    </Td>
                  </tr>
                ))}
              </tbody>
            </Table>
          )}
        </CardContent>
      </Card>

      {editing && <CompanyForm key={editing.id} company={editing} onDone={() => undefined} onCancel={() => setOpen(null)} />}
    </div>
  );
}

const colour = z.string().regex(/^(#[0-9A-Fa-f]{6})?$/, "#RRGGBB");

function useSchema() {
  const { t } = useTranslation();
  return z.object({
    name: z.string().trim().min(1, t("validation.required")).max(120),
    jobCodePrefix: z.string().regex(/^[A-Z]{2,6}$/, t("admin.org.jobCodePrefixHint")),
    displayName: z.string().max(120),
    careersEmail: z.union([z.literal(""), z.email(t("validation.email"))]),
    primaryColor: colour,
    accentColor: colour,
    archived: z.boolean(),
  });
}
type Values = z.infer<ReturnType<typeof useSchema>>;

function CompanyForm({ company, onDone, onCancel }: { company?: CompanyView; onDone: (id: string) => void; onCancel: () => void }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);
  const form = useForm<Values>({
    resolver: zodResolver(useSchema()),
    values: {
      name: company?.name ?? "",
      jobCodePrefix: company?.jobCodePrefix ?? "",
      displayName: company?.displayName ?? "",
      careersEmail: company?.careersEmail ?? "",
      primaryColor: company?.primaryColor ?? "",
      accentColor: company?.accentColor ?? "",
      archived: company?.archived ?? false,
    },
    resetOptions: { keepDirtyValues: true },
  });
  const refresh = async () => {
    await queryClient.invalidateQueries({ queryKey: LIST_KEY });
    await queryClient.invalidateQueries({ queryKey: ["companies"] });
  };
  const save = useMutation({
    mutationFn: (v: Values) => {
      const body = {
        name: v.name.trim(),
        jobCodePrefix: v.jobCodePrefix,
        displayName: v.displayName.trim() || null,
        careersEmail: v.careersEmail || null,
        primaryColor: v.primaryColor || null,
        accentColor: v.accentColor || null,
        archived: v.archived,
      };
      return company
        ? call(() => api.PUT("/api/admin/companies/{id}", { params: { path: { id: company.id } }, body }))
        : call(() => api.POST("/api/admin/companies", { body }));
    },
    onSuccess: async (saved) => {
      setMessage({ ok: true, text: t("admin.companies.saved") });
      await refresh();
      onDone(saved.id);
    },
    onError: (e) => {
      const text = applyServerErrors(e, form.setError, FIELDS);
      setMessage(text ? { ok: false, text } : null);
    },
  });
  const remove = useMutation({
    mutationFn: () => call(() => api.DELETE("/api/admin/companies/{id}", { params: { path: { id: company!.id } } })),
    onSuccess: async () => {
      await refresh();
      onCancel();
    },
    onError: (e) => setMessage({ ok: false, text: e.message }),
  });
  const err = form.formState.errors;

  return (
    <Card data-testid="company-form">
      <CardHeader>
        <CardTitle>{company ? company.name : t("admin.companies.new")}</CardTitle>
      </CardHeader>
      <CardContent className="flex flex-col gap-6">
        <form className="flex flex-col gap-4" noValidate onSubmit={form.handleSubmit((v) => save.mutate(v))}>
          <div className="grid gap-4 md:grid-cols-2">
            <Field help="companies.name" label={t("admin.companies.fields.name")} error={err.name?.message}>
              <Input autoComplete="off" {...form.register("name")} />
            </Field>
            <Field help="companies.jobCodePrefix" label={t("admin.companies.fields.jobCodePrefix")} error={err.jobCodePrefix?.message} hint={t("admin.companies.prefixHint")}>
              <Input className="uppercase" maxLength={6} {...form.register("jobCodePrefix", { setValueAs: (v: string) => v.toUpperCase() })} />
            </Field>
            <Field help="companies.displayName" label={t("admin.companies.fields.displayName")} error={err.displayName?.message} hint={t("admin.companies.displayNameHint")}>
              <Input {...form.register("displayName")} />
            </Field>
            <Field help="companies.careersEmail" label={t("admin.companies.fields.careersEmail")} error={err.careersEmail?.message} hint={t("admin.companies.inheritHint")}>
              <Input type="email" {...form.register("careersEmail")} />
            </Field>
            <ColourField form={form} name="primaryColor" label={t("admin.companies.fields.primaryColor")} />
            <ColourField form={form} name="accentColor" label={t("admin.companies.fields.accentColor")} />
          </div>
          {company && (
            <label className="flex items-start gap-2 text-sm">
              <input type="checkbox" className="mt-1" {...form.register("archived")} />
              <span>
                <span className="flex items-center gap-1 font-medium">
                  {t("admin.companies.fields.archived")} <HelpButton topic="companies.archived" label={t("admin.companies.fields.archived")} />
                </span>
                <span className="block text-xs text-muted-foreground">{t("admin.companies.archivedHint")}</span>
              </span>
            </label>
          )}
          {message && <Alert variant={message.ok ? "success" : "error"}>{message.text}</Alert>}
          <div className="flex flex-wrap gap-2">
            <Button type="submit" disabled={save.isPending}>
              {save.isPending ? t("common.saving") : company ? t("common.save") : t("admin.companies.create")}
            </Button>
            <Button variant="ghost" onClick={onCancel}>
              {t("common.close")}
            </Button>
            {company && company.jobs === 0 && (
              <Button
                variant="ghost"
                className="ms-auto text-danger"
                disabled={remove.isPending}
                onClick={() => {
                  if (window.confirm(t("admin.companies.confirmDelete", { name: company.name }))) remove.mutate();
                }}
              >
                {t("admin.companies.delete")}
              </Button>
            )}
          </div>
        </form>
        {company && <CompanyLogos id={company.id} />}
      </CardContent>
    </Card>
  );
}

function ColourField({ form, name, label }: { form: UseFormReturn<Values>; name: "primaryColor" | "accentColor"; label: string }) {
  const { t } = useTranslation();
  const value = useWatch({ control: form.control, name });
  return (
    <Field help={`companies.${name}`} label={label} hint={t("admin.companies.inheritHint")} error={form.formState.errors[name]?.message}>
      <div className="flex items-center gap-2">
        <input
          type="color"
          aria-label={label}
          className="size-9 shrink-0 cursor-pointer rounded-md border border-border bg-background p-0.5"
          value={isHex(value) ? value : "#808080"}
          onChange={(e) => form.setValue(name, e.target.value, { shouldDirty: true, shouldValidate: true })}
        />
        <Input placeholder={t("admin.companies.useGroups")} maxLength={7} {...form.register(name)} />
      </div>
    </Field>
  );
}

function CompanyLogos({ id }: { id: string }) {
  const { t } = useTranslation();
  const key = ["admin", "companies", id, "images"];
  const images = useQuery({
    queryKey: key,
    queryFn: () => call(() => api.GET("/api/admin/companies/{id}/images", { params: { path: { id } } })),
    refetchInterval: (q) => (q.state.data?.some((s) => s.latest?.status === "Pending") ? 2000 : false),
  });
  return (
    <section className="flex flex-col gap-3" data-help-scope>
      <h2 className="flex items-center gap-1 font-medium">
        {t("admin.companies.logos")} <HelpButton topic="companies.logos" label={t("admin.companies.logos")} />
      </h2>
      <p className="text-sm text-muted-foreground">{t("admin.companies.logosIntro")}</p>
      {images.isError && <Alert>{images.error.message}</Alert>}
      <div className="grid gap-4 md:grid-cols-2">
        {LOGO_SLOTS.map((slot) => (
          <LogoSlot
            key={slot}
            slot={slot}
            state={images.data?.find((s) => s.slot === slot)}
            uploadUrl={`/api/admin/companies/${id}/images/${slot}`}
            remove={() => call(() => api.DELETE("/api/admin/companies/{id}/images/{slot}", { params: { path: { id, slot } } }))}
            queryKey={key}
          />
        ))}
      </div>
    </section>
  );
}
