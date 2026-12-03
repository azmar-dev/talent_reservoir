import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { api, call, type Schemas } from "@/api/client";
import { Field } from "@/components/field";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input, Select } from "@/components/ui/input";
import { applyServerErrors, timeZones } from "@/lib/forms";

export const Route = createFileRoute("/_app/admin/organization")({ component: OrganizationPage });

const optionalHex = z.string().regex(/^(#[0-9A-Fa-f]{6})?$/, "#RRGGBB");

function OrganizationPage() {
  const { t } = useTranslation();
  const org = useQuery({ queryKey: ["admin", "organization"], queryFn: () => call(() => api.GET("/api/admin/organization")) });
  return (
    <div className="flex flex-col gap-6">
      <h1 className="text-2xl font-semibold">{t("admin.org.title")}</h1>
      {org.isError && <Alert>{org.error.message}</Alert>}
      {org.data && <OrganizationForm org={org.data} />}
    </div>
  );
}

function OrganizationForm({ org }: { org: Schemas["OrganizationResponse"] }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);
  const s = org.settings;
  const schema = z.object({
    name: z.string().min(1, t("validation.required")).max(200),
    displayName: z.string().min(1, t("validation.required")).max(120),
    primaryColor: optionalHex,
    secondaryColor: optionalHex,
    fontFamily: z.string().max(100),
    careersEmail: z.union([z.literal(""), z.email(t("validation.email"))]),
    jobCodePrefix: z.string().regex(/^[A-Z]{2,6}$/, t("admin.org.jobCodePrefixHint")),
    defaultTimeZone: z.string(),
    defaultPhoneRegion: z.string().regex(/^([A-Za-z]{2})?$/, t("admin.org.phoneRegionHint")),
  });
  type Values = z.infer<typeof schema>;
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    values: {
      name: org.name,
      displayName: s.branding?.displayName ?? "",
      primaryColor: s.branding?.primaryColor ?? "",
      secondaryColor: s.branding?.secondaryColor ?? "",
      fontFamily: s.branding?.fontFamily ?? "",
      careersEmail: s.careersEmail ?? "",
      jobCodePrefix: s.jobCodePrefix ?? "JOB",
      defaultTimeZone: s.defaultTimeZone ?? "UTC",
      defaultPhoneRegion: s.defaultPhoneRegion ?? "",
    },
  });
  const save = useMutation({
    mutationFn: (v: Values) =>
      call(() =>
        api.PUT("/api/admin/organization", {
          body: {
            name: v.name,
            settings: {
              ...s,
              branding: {
                ...s.branding,
                displayName: v.displayName,
                primaryColor: v.primaryColor || null,
                secondaryColor: v.secondaryColor || null,
                fontFamily: v.fontFamily || null,
              },
              careersEmail: v.careersEmail || null,
              jobCodePrefix: v.jobCodePrefix,
              defaultTimeZone: v.defaultTimeZone,
              defaultPhoneRegion: v.defaultPhoneRegion ? v.defaultPhoneRegion.toUpperCase() : null,
            },
          },
        }),
      ),
    onSuccess: async () => {
      setMessage({ ok: true, text: t("admin.org.saved") });
      await queryClient.invalidateQueries({ queryKey: ["admin", "organization"] });
      await queryClient.invalidateQueries({ queryKey: ["me"] });
    },
    onError: (e) => {
      const text = applyServerErrors(e, form.setError, ["name"]);
      setMessage(text ? { ok: false, text } : null);
    },
  });
  const err = form.formState.errors;

  return (
    <form className="grid gap-6 lg:grid-cols-2" noValidate onSubmit={form.handleSubmit((v) => save.mutate(v))}>
      {message && (
        <Alert variant={message.ok ? "success" : "error"} className="lg:col-span-2">
          {message.text}
        </Alert>
      )}
      <Card>
        <CardHeader>
          <CardTitle>{t("admin.org.general")}</CardTitle>
        </CardHeader>
        <CardContent className="flex flex-col gap-4">
          <Field label={t("admin.org.name")} error={err.name?.message}>
            <Input {...form.register("name")} />
          </Field>
          <Field label={t("admin.org.careersEmail")} error={err.careersEmail?.message} hint={t("admin.org.careersEmailHint")}>
            <Input type="email" {...form.register("careersEmail")} />
          </Field>
          <Field label={t("admin.org.jobCodePrefix")} error={err.jobCodePrefix?.message} hint={t("admin.org.jobCodePrefixHint")}>
            <Input className="uppercase" maxLength={6} {...form.register("jobCodePrefix", { setValueAs: (v: string) => v.toUpperCase() })} />
          </Field>
          <Field label={t("admin.org.timeZone")}>
            <Select {...form.register("defaultTimeZone")}>
              {timeZones.map((tz) => (
                <option key={tz} value={tz}>
                  {tz}
                </option>
              ))}
            </Select>
          </Field>
          <Field label={t("admin.org.phoneRegion")} error={err.defaultPhoneRegion?.message} hint={t("admin.org.phoneRegionHint")}>
            <Input maxLength={2} className="uppercase" {...form.register("defaultPhoneRegion")} />
          </Field>
        </CardContent>
      </Card>
      <Card>
        <CardHeader>
          <CardTitle>{t("admin.org.branding")}</CardTitle>
        </CardHeader>
        <CardContent className="flex flex-col gap-4">
          <Field label={t("admin.org.displayName")} error={err.displayName?.message}>
            <Input {...form.register("displayName")} />
          </Field>
          <Field label={t("admin.org.primaryColor")} error={err.primaryColor?.message}>
            <Input placeholder="#1F6FEB" {...form.register("primaryColor")} />
          </Field>
          <Field label={t("admin.org.secondaryColor")} error={err.secondaryColor?.message}>
            <Input placeholder="#6E7781" {...form.register("secondaryColor")} />
          </Field>
          <Field label={t("admin.org.fontFamily")} error={err.fontFamily?.message}>
            <Input {...form.register("fontFamily")} />
          </Field>
          <p className="text-xs text-muted-foreground">{t("admin.org.logoLater")}</p>
        </CardContent>
      </Card>
      <div className="lg:col-span-2">
        <Button type="submit" disabled={save.isPending}>
          {save.isPending ? t("common.saving") : t("common.save")}
        </Button>
      </div>
    </form>
  );
}
