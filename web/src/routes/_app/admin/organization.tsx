import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { useEffect, useRef, useState, type CSSProperties } from "react";
import { useForm, useWatch, type UseFormReturn } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { api, call, uploadFile, type Schemas } from "@/api/client";
import { Field } from "@/components/field";
import { HelpButton } from "@/help/help-button";
import { useTheme } from "@/components/theme-provider";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input, Select } from "@/components/ui/input";
import { applyServerErrors, timeZones } from "@/lib/forms";
import { FONTS, isHex, loadFonts, themeVariables, type Mode } from "@/lib/theme";

export const Route = createFileRoute("/_app/admin/organization")({ component: OrganizationPage });

const CORNERS = ["square", "soft", "round"] as const;
const HEADERS = ["plain", "brand"] as const;
const MODES = ["light", "dark", "system"] as const;
const FONT_KEYS = Object.keys(FONTS) as [string, ...string[]];
const SLOTS = ["logo-light", "logo-dark", "icon"] as const;
const MAX_IMAGE_BYTES = 5 * 1024 * 1024;
const IMAGE_TYPES = ["image/png", "image/jpeg", "image/webp"];

function OrganizationPage() {
  const { t } = useTranslation();
  const org = useQuery({ queryKey: ["admin", "organization"], queryFn: () => call(() => api.GET("/api/admin/organization")) });
  return (
    <div className="flex flex-col gap-6">
      <h1 className="text-2xl font-semibold">{t("admin.org.title")}</h1>
      {org.isError && <Alert>{org.error.message}</Alert>}
      {org.data && <OrganizationForm org={org.data} />}
      <LogoSlots />
    </div>
  );
}

const colour = z.string().regex(/^(#[0-9A-Fa-f]{6})?$/, "#RRGGBB");

function useSchema() {
  const { t } = useTranslation();
  return z.object({
    name: z.string().min(1, t("validation.required")).max(200),
    displayName: z.string().min(1, t("validation.required")).max(120),
    primaryColor: colour,
    accentColor: colour,
    darkSurfaceColor: colour,
    mutedColor: colour,
    headingFont: z.enum(FONT_KEYS),
    bodyFont: z.enum(FONT_KEYS),
    cornerStyle: z.enum(CORNERS),
    headerStyle: z.enum(HEADERS),
    defaultMode: z.enum(MODES),
    careersEmail: z.union([z.literal(""), z.email(t("validation.email"))]),
    jobCodePrefix: z.string().regex(/^[A-Z]{2,6}$/, t("admin.org.jobCodePrefixHint")),
    defaultTimeZone: z.string(),
    defaultPhoneRegion: z.string().regex(/^([A-Za-z]{2})?$/, t("admin.org.phoneRegionHint")),
  });
}
type Values = z.infer<ReturnType<typeof useSchema>>;

const oneOf = <T extends string>(list: readonly T[], v: string | undefined, fallback: T): T => (list.includes(v as T) ? (v as T) : fallback);

function OrganizationForm({ org }: { org: Schemas["OrganizationResponse"] }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);
  const s = org.settings;
  const b = s.branding ?? {};
  const form = useForm<Values>({
    resolver: zodResolver(useSchema()),
    values: {
      name: org.name,
      displayName: b.displayName ?? "",
      primaryColor: b.primaryColor ?? "",
      accentColor: b.accentColor ?? "",
      darkSurfaceColor: b.darkSurfaceColor ?? "",
      mutedColor: b.mutedColor ?? "",
      headingFont: FONTS[b.headingFont ?? ""] ? b.headingFont! : "system",
      bodyFont: FONTS[b.bodyFont ?? ""] ? b.bodyFont! : "system",
      cornerStyle: oneOf(CORNERS, b.cornerStyle, "soft"),
      headerStyle: oneOf(HEADERS, b.headerStyle, "plain"),
      defaultMode: oneOf(MODES, b.defaultMode, "light"),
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
                displayName: v.displayName,
                primaryColor: v.primaryColor || null,
                accentColor: v.accentColor || null,
                darkSurfaceColor: v.darkSurfaceColor || null,
                mutedColor: v.mutedColor || null,
                headingFont: v.headingFont,
                bodyFont: v.bodyFont,
                cornerStyle: v.cornerStyle,
                headerStyle: v.headerStyle,
                defaultMode: v.defaultMode,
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
      await queryClient.invalidateQueries({ queryKey: ["branding"] });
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
          <Field help="organization.name" label={t("admin.org.name")} error={err.name?.message}>
            <Input {...form.register("name")} />
          </Field>
          <Field help="organization.displayName" label={t("admin.org.displayName")} error={err.displayName?.message}>
            <Input {...form.register("displayName")} />
          </Field>
          <Field help="organization.careersEmail" label={t("admin.org.careersEmail")} error={err.careersEmail?.message} hint={t("admin.org.careersEmailHint")}>
            <Input type="email" {...form.register("careersEmail")} />
          </Field>
          <Field help="organization.jobCodePrefix" label={t("admin.org.jobCodePrefix")} error={err.jobCodePrefix?.message} hint={t("admin.org.jobCodePrefixHint")}>
            <Input className="uppercase" maxLength={6} {...form.register("jobCodePrefix", { setValueAs: (v: string) => v.toUpperCase() })} />
          </Field>
          <Field help="organization.timeZone" label={t("admin.org.timeZone")}>
            <Select {...form.register("defaultTimeZone")}>
              {timeZones.map((tz) => (
                <option key={tz} value={tz}>
                  {tz}
                </option>
              ))}
            </Select>
          </Field>
          <Field help="organization.phoneRegion" label={t("admin.org.phoneRegion")} error={err.defaultPhoneRegion?.message} hint={t("admin.org.phoneRegionHint")}>
            <Input maxLength={2} className="uppercase" {...form.register("defaultPhoneRegion")} />
          </Field>
        </CardContent>
      </Card>

      <Card>
        <CardHeader>
          <CardTitle className="flex items-center gap-1">
            {t("admin.org.appearance")} <HelpButton topic="organization.appearance" label={t("admin.org.appearance")} />
          </CardTitle>
        </CardHeader>
        <CardContent className="flex flex-col gap-4">
          <p className="text-sm text-muted-foreground">{t("admin.org.appearanceIntro")}</p>
          <div className="grid gap-4 sm:grid-cols-2">
            <ColourField form={form} name="primaryColor" label={t("admin.org.primaryColor")} hint={t("admin.org.primaryColorHint")} />
            <ColourField form={form} name="accentColor" label={t("admin.org.accentColor")} hint={t("admin.org.accentColorHint")} />
            <ColourField form={form} name="darkSurfaceColor" label={t("admin.org.darkSurfaceColor")} />
            <ColourField form={form} name="mutedColor" label={t("admin.org.mutedColor")} />
            <FontField form={form} name="headingFont" label={t("admin.org.headingFont")} />
            <FontField form={form} name="bodyFont" label={t("admin.org.bodyFont")} />
            <Field help="organization.cornerStyle" label={t("admin.org.cornerStyle")}>
              <Select {...form.register("cornerStyle")}>
                {CORNERS.map((c) => (
                  <option key={c} value={c}>
                    {t(`admin.org.corners.${c}`)}
                  </option>
                ))}
              </Select>
            </Field>
            <Field help="organization.headerStyle" label={t("admin.org.headerStyle")}>
              <Select {...form.register("headerStyle")}>
                {HEADERS.map((h) => (
                  <option key={h} value={h}>
                    {t(`admin.org.headers.${h}`)}
                  </option>
                ))}
              </Select>
            </Field>
          </div>
          <Field help="organization.defaultMode" label={t("admin.org.defaultMode")} hint={t("admin.org.modeHint")}>
            <Select {...form.register("defaultMode")}>
              {MODES.map((m) => (
                <option key={m} value={m}>
                  {t(`admin.org.modes.${m}`)}
                </option>
              ))}
            </Select>
          </Field>
        </CardContent>
      </Card>

      <div className="lg:col-span-2">
        <Preview form={form} />
      </div>

      <div className="lg:col-span-2">
        <Button type="submit" disabled={save.isPending}>
          {save.isPending ? t("common.saving") : t("common.save")}
        </Button>
      </div>
    </form>
  );
}

type ColourName = "primaryColor" | "accentColor" | "darkSurfaceColor" | "mutedColor";

const FIELD_HELP = {
  primaryColor: "organization.primaryColor",
  accentColor: "organization.accentColor",
  darkSurfaceColor: "organization.darkSurfaceColor",
  mutedColor: "organization.mutedColor",
  headingFont: "organization.fonts",
  bodyFont: "organization.fonts",
} as const;

function ColourField({ form, name, label, hint }: { form: UseFormReturn<Values>; name: ColourName; label: string; hint?: string }) {
  const { t } = useTranslation();
  const value = useWatch({ control: form.control, name });
  const field = form.register(name);
  return (
    <Field help={FIELD_HELP[name]} label={label} hint={hint} error={form.formState.errors[name]?.message}>
      <div className="flex items-center gap-2">
        <input
          type="color"
          aria-label={label}
          className="size-9 shrink-0 cursor-pointer rounded-md border border-border bg-background p-0.5"
          value={isHex(value) ? value : "#808080"}
          onChange={(e) => form.setValue(name, e.target.value, { shouldDirty: true, shouldValidate: true })}
        />
        <Input placeholder={t("admin.org.useDefault")} maxLength={7} {...field} />
        {value && (
          <Button size="sm" variant="ghost" onClick={() => form.setValue(name, "", { shouldDirty: true, shouldValidate: true })}>
            {t("admin.org.useDefault")}
          </Button>
        )}
      </div>
    </Field>
  );
}

function FontField({ form, name, label }: { form: UseFormReturn<Values>; name: "headingFont" | "bodyFont"; label: string }) {
  const value = useWatch({ control: form.control, name });
  useEffect(() => {
    void FONTS[value]?.load?.();
  }, [value]);
  return (
    <Field help={FIELD_HELP[name]} label={label}>
      <Select {...form.register(name)} style={{ fontFamily: FONTS[value]?.family }}>
        {Object.entries(FONTS).map(([key, f]) => (
          <option key={key} value={key}>
            {f.label}
          </option>
        ))}
      </Select>
    </Field>
  );
}

/** Live preview of the unsaved settings in both modes, using the same theme engine as the app. */
function Preview({ form }: { form: UseFormReturn<Values> }) {
  const { t } = useTranslation();
  const { branding } = useTheme();
  const v = useWatch({ control: form.control });
  const [mode, setMode] = useState<Mode>("light");
  const input = { ...v, primaryColor: v.primaryColor || null, accentColor: v.accentColor || null, darkSurfaceColor: v.darkSurfaceColor || null, mutedColor: v.mutedColor || null };
  useEffect(() => {
    void loadFonts(input);
  }, [input.headingFont, input.bodyFont]); // eslint-disable-line react-hooks/exhaustive-deps
  const vars = themeVariables(input, mode);
  const brandHeader = v.headerStyle === "brand";
  const darkHeader = brandHeader ? vars["--color-brand-foreground"] === "#ffffff" : mode === "dark";
  const logo = darkHeader ? branding?.logoDarkUrl : branding?.logoLightUrl;

  return (
    <Card>
      <CardHeader className="flex flex-row items-center justify-between">
        <CardTitle>{t("admin.org.preview")}</CardTitle>
        <div className="flex gap-1" role="group" aria-label={t("admin.org.preview")}>
          {(["light", "dark"] as const).map((m) => (
            <Button key={m} size="sm" variant={mode === m ? "default" : "outline"} aria-pressed={mode === m} onClick={() => setMode(m)}>
              {t(`admin.org.modes.${m}`)}
            </Button>
          ))}
        </div>
      </CardHeader>
      <CardContent>
        <div
          data-testid="theme-preview"
          className="overflow-hidden rounded-lg border border-border bg-background text-foreground"
          style={{ ...(vars as CSSProperties), fontFamily: vars["--font-body"], colorScheme: mode }}
        >
          <div className={`flex items-center gap-4 px-4 py-3 ${brandHeader ? "bg-brand text-brand-foreground" : "border-b border-border"}`}>
            {logo ? <img src={logo} alt="" className="h-7 max-w-40 object-contain" /> : <span style={{ fontFamily: vars["--font-heading"] }} className="font-semibold">{v.displayName}</span>}
            <span className="border-b-2 border-accent px-2 py-1 text-sm font-medium">{t("admin.org.previewNav")}</span>
            <span className="px-2 py-1 text-sm opacity-80">{t("admin.org.previewNav2")}</span>
          </div>
          <div className="flex flex-col gap-3 p-5">
            <h3 className="text-xl font-semibold" style={{ fontFamily: vars["--font-heading"] }}>
              {t("admin.org.previewHeading")}
            </h3>
            <p className="text-sm">{t("admin.org.previewBody")}</p>
            <div className="rounded-md bg-muted p-3 text-sm text-muted-foreground">{t("admin.org.previewMuted")}</div>
            <div className="flex flex-wrap items-center gap-2">
              <span className="inline-flex h-9 items-center rounded-md bg-primary px-4 text-sm font-medium text-primary-foreground">{t("admin.org.previewButton")}</span>
              <span className="inline-flex h-9 items-center rounded-md border border-border px-4 text-sm">{t("admin.org.previewSecondary")}</span>
              <span className="text-sm text-primary underline">{t("nav.home")}</span>
            </div>
          </div>
        </div>
      </CardContent>
    </Card>
  );
}

function LogoSlots() {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const images = useQuery({
    queryKey: ["admin", "branding-images"],
    queryFn: () => call(() => api.GET("/api/admin/organization/images")),
    // While a file is being scanned and converted, check every 2 s.
    refetchInterval: (q) => (q.state.data?.some((s) => s.latest?.status === "Pending") ? 2000 : false),
  });
  const activeIds = images.data?.map((s) => s.active?.id ?? "").join();
  useEffect(() => {
    if (activeIds !== undefined) void queryClient.invalidateQueries({ queryKey: ["branding"] });
  }, [activeIds, queryClient]);

  return (
    <Card data-help-scope>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
          {t("admin.org.logos")} <HelpButton topic="organization.logos" label={t("admin.org.logos")} />
        </CardTitle>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        <p className="text-sm text-muted-foreground">{t("admin.org.logosIntro")}</p>
        {images.isError && <Alert>{images.error.message}</Alert>}
        <div className="grid gap-4 md:grid-cols-3">
          {SLOTS.map((slot) => (
            <LogoSlot key={slot} slot={slot} state={images.data?.find((s) => s.slot === slot)} />
          ))}
        </div>
      </CardContent>
    </Card>
  );
}

function LogoSlot({ slot, state }: { slot: (typeof SLOTS)[number]; state: Schemas["BrandingImageSlot"] | undefined }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const input = useRef<HTMLInputElement>(null);
  const [error, setError] = useState<string | null>(null);
  const refresh = () => queryClient.invalidateQueries({ queryKey: ["admin", "branding-images"] });
  const upload = useMutation({
    mutationFn: (file: File) => uploadFile(`/api/admin/organization/images/${slot}`, file),
    onSuccess: refresh,
    onError: (e) => setError(e.message),
  });
  const remove = useMutation({
    mutationFn: () => call(() => api.DELETE("/api/admin/organization/images/{slot}", { params: { path: { slot } } })),
    onSuccess: refresh,
    onError: (e) => setError(e.message),
  });
  const active = state?.active;
  const latest = state?.latest;
  // Each slot is previewed on the kind of background it is meant for.
  const backdrop = slot === "logo-dark" ? "bg-neutral-900" : "bg-white";

  return (
    <div className="flex flex-col gap-3 rounded-lg border border-border p-4" data-testid={`slot-${slot}`}>
      <div>
        <p className="text-sm font-medium">{t(`admin.org.slot.${slot}.title`)}</p>
        <p className="text-xs text-muted-foreground">{t(`admin.org.slot.${slot}.hint`)}</p>
      </div>
      <div className={`flex h-24 items-center justify-center rounded-md border border-border p-3 ${backdrop}`}>
        {active?.url ? (
          <img src={active.url} alt={t(`admin.org.slot.${slot}.title`)} className="max-h-full max-w-full object-contain" />
        ) : (
          <span className={`text-xs ${slot === "logo-dark" ? "text-neutral-400" : "text-neutral-500"}`}>{t("admin.org.noImage")}</span>
        )}
      </div>
      {latest?.status === "Pending" && <p className="text-xs text-muted-foreground" role="status">{t("admin.org.processing")}</p>}
      {latest?.status === "Rejected" && latest.error && <Alert>{t("admin.org.rejected", { reason: latest.error })}</Alert>}
      {error && <Alert>{error}</Alert>}
      <input
        ref={input}
        type="file"
        accept={IMAGE_TYPES.join(",")}
        className="sr-only"
        aria-label={t(`admin.org.slot.${slot}.title`)}
        onChange={(e) => {
          const file = e.target.files?.[0];
          e.target.value = "";
          setError(null);
          if (!file) return;
          if (!IMAGE_TYPES.includes(file.type)) return setError(t("admin.org.wrongType"));
          if (file.size > MAX_IMAGE_BYTES) return setError(t("admin.org.tooLarge"));
          upload.mutate(file);
        }}
      />
      <div className="flex gap-2">
        <Button size="sm" variant="outline" onClick={() => input.current?.click()} disabled={upload.isPending}>
          {active ? t("admin.org.replace") : t("admin.org.upload")}
        </Button>
        {active && (
          <Button
            size="sm"
            variant="ghost"
            onClick={() => {
              if (window.confirm(t("admin.org.confirmRemove"))) remove.mutate();
            }}
            disabled={remove.isPending}
          >
            {t("admin.org.remove")}
          </Button>
        )}
      </div>
    </div>
  );
}
