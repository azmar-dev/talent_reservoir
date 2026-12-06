import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Award,
  Briefcase,
  Calendar,
  Clock,
  Globe,
  GraduationCap,
  Handshake,
  Heart,
  House,
  Lightbulb,
  Loader2,
  MapPin,
  Plus,
  Rocket,
  ShieldCheck,
  Sparkles,
  Star,
  Target,
  Trash2,
  TrendingUp,
  Users,
  Wallet,
  type LucideIcon,
} from "lucide-react";
import { useEffect, useRef, useState } from "react";
import { useTranslation } from "react-i18next";
import { api, ApiError, call } from "@/api/client";
import { cardQuery, drawCardPreview, type CardDesign, type CardHighlight, type CardSettings } from "@/api/social";
import { Field } from "@/components/field";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input, Select } from "@/components/ui/input";
import { HelpButton } from "@/help/help-button";
import { cn } from "@/lib/utils";

/** Icons the extractor can draw (fonts/Lucide-Subset.ttf), shown the same way here. */
export const ICONS: Record<string, LucideIcon> = {
  target: Target,
  "trending-up": TrendingUp,
  users: Users,
  heart: Heart,
  star: Star,
  clock: Clock,
  globe: Globe,
  briefcase: Briefcase,
  "graduation-cap": GraduationCap,
  "shield-check": ShieldCheck,
  house: House,
  rocket: Rocket,
  award: Award,
  lightbulb: Lightbulb,
  handshake: Handshake,
  wallet: Wallet,
  sparkles: Sparkles,
  calendar: Calendar,
  "map-pin": MapPin,
};

const LANGUAGES = ["en", "ar", "ckb"] as const;
type Lang = (typeof LANGUAGES)[number];
const SHOW = ["showLogo", "showOrgName", "showDetails", "showTagline", "showHighlights", "showApply"] as const;
const PREVIEW_DELAY_MS = 600;

/** Admin → Social → Post image (ADR 0025): a built-in layout, its size, colours, wording and highlights, with a live preview. */
export function CardDesigner() {
  const settings = useQuery(cardQuery());
  if (settings.isError) return <Alert>{settings.error.message}</Alert>;
  if (!settings.data) return null;
  return <Designer settings={settings.data} />;
}

function Designer({ settings }: { settings: CardSettings }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [design, setDesign] = useState<CardDesign>(settings.design);
  const [lang, setLang] = useState<Lang>("en");
  const [saved, setSaved] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [fieldErrors, setFieldErrors] = useState<Record<string, string>>({});
  const dirty = JSON.stringify(design) !== JSON.stringify(settings.design);

  const set = (patch: Partial<CardDesign>) => {
    setSaved(false);
    setDesign((d) => ({ ...d, ...patch }));
  };

  const save = useMutation({
    mutationFn: () => call(() => api.PUT("/api/admin/social/card", { body: design })),
    onMutate: () => {
      setError(null);
      setFieldErrors({});
    },
    onSuccess: (data) => {
      queryClient.setQueryData(cardQuery().queryKey, data);
      setDesign(data.design);
      setSaved(true);
    },
    onError: (e) => {
      const errors = e instanceof ApiError ? Object.fromEntries(Object.entries(e.fieldErrors).map(([k, v]) => [k, v.join(" ")])) : {};
      setFieldErrors(errors);
      setError(Object.keys(errors).length ? t("admin.card.fixErrors") : e.message);
    },
  });

  const defaults = settings.defaults[design.layout ?? "classic"]?.[lang];
  const words = design.words?.[lang] ?? {};
  const setWords = (patch: { headline?: string; tagline?: string; button?: string }) =>
    set({ words: { ...design.words, [lang]: { ...words, ...patch } } });
  const highlights = design.highlights ?? settings.defaultHighlights;
  const setHighlights = (list: CardHighlight[] | null) => set({ highlights: list });
  const fe = (key: string) => fieldErrors[key];

  return (
    <Card data-testid="card-designer">
      <CardHeader>
        <div className="flex items-center gap-1">
          <CardTitle>{t("admin.card.title")}</CardTitle>
          <HelpButton topic="social.card" label={t("admin.card.title")} />
        </div>
        <p className="text-sm text-muted-foreground">{t("admin.card.intro")}</p>
      </CardHeader>
      <CardContent className="grid gap-6 lg:grid-cols-[minmax(0,1fr)_minmax(0,1.1fr)]">
        <div className="flex flex-col gap-5">
          {error && <Alert>{error}</Alert>}
          {saved && !dirty && <Alert variant="info">{t("admin.card.saved")}</Alert>}

          <fieldset data-help-scope className="flex flex-col gap-2">
            <legend className="mb-1 flex items-center gap-1 text-sm font-medium">
              {t("admin.card.layout")} <HelpButton topic="social.cardLayout" label={t("admin.card.layout")} />
            </legend>
            <div className="grid grid-cols-2 gap-2">
              {settings.layouts.map((l) => (
                <label
                  key={l}
                  className={cn(
                    "flex cursor-pointer flex-col gap-0.5 rounded-md border p-2 text-sm",
                    design.layout === l ? "border-primary bg-primary/5" : "border-border",
                  )}
                >
                  <span className="flex items-center gap-2 font-medium">
                    <input type="radio" name="card-layout" value={l} checked={design.layout === l} onChange={() => set({ layout: l })} />
                    {t(`admin.card.layouts.${l}`)}
                  </span>
                  <span className="text-xs text-muted-foreground">{t(`admin.card.layoutHints.${l}`)}</span>
                </label>
              ))}
            </div>
          </fieldset>

          <Field help="social.cardSize" label={t("admin.card.size")} error={fe("size")}>
            <Select value={design.size ?? "landscape"} onChange={(e) => set({ size: e.target.value })} data-testid="card-size">
              {settings.sizes.map((s) => (
                <option key={s} value={s}>
                  {t(`admin.card.sizes.${s}`)}
                </option>
              ))}
            </Select>
          </Field>

          <fieldset data-help-scope className="flex flex-col gap-2">
            <legend className="mb-1 flex items-center gap-1 text-sm font-medium">
              {t("admin.card.colours")} <HelpButton topic="social.cardColours" label={t("admin.card.colours")} />
            </legend>
            <label className="flex items-center gap-2 text-sm">
              <input
                type="checkbox"
                checked={design.useBrandColors ?? true}
                onChange={(e) =>
                  set(e.target.checked ? { useBrandColors: true, primary: null, accent: null } : { useBrandColors: false, primary: design.primary ?? "#1F2937", accent: design.accent ?? "#F59E0B" })
                }
              />
              {t("admin.card.useBrand")}
            </label>
            {design.useBrandColors === false && (
              <div className="grid grid-cols-2 gap-3">
                {(["primary", "accent"] as const).map((k) => (
                  <Field key={k} help={COLOUR_HELP[k]} label={t(`admin.card.${k}`)} error={fe(k)}>
                    <Input type="color" className="h-9 p-1" value={design[k] ?? "#000000"} onChange={(e) => set({ [k]: e.target.value.toUpperCase() })} />
                  </Field>
                ))}
              </div>
            )}
          </fieldset>

          <fieldset data-help-scope className="flex flex-col gap-1.5">
            <legend className="mb-1 flex items-center gap-1 text-sm font-medium">
              {t("admin.card.parts")} <HelpButton topic="social.cardParts" label={t("admin.card.parts")} />
            </legend>
            <div className="grid grid-cols-2 gap-1.5">
              {SHOW.map((k) => (
                <label key={k} className="flex items-center gap-2 text-sm">
                  <input type="checkbox" checked={design[k] ?? true} onChange={(e) => set({ [k]: e.target.checked })} />
                  {t(`admin.card.show.${k}`)}
                </label>
              ))}
            </div>
          </fieldset>

          <fieldset data-help-scope className="flex flex-col gap-3">
            <legend className="mb-1 flex items-center gap-1 text-sm font-medium">
              {t("admin.card.words")} <HelpButton topic="social.cardWords" label={t("admin.card.words")} />
            </legend>
            <Field help="social.cardLanguage" label={t("admin.card.language")}>
              <Select value={lang} onChange={(e) => setLang(e.target.value as Lang)} data-testid="card-language">
                {LANGUAGES.map((l) => (
                  <option key={l} value={l}>
                    {t(`jobs.publish.languages.${l}`)}
                  </option>
                ))}
              </Select>
            </Field>
            <div dir={lang === "en" ? "ltr" : "rtl"} className="flex flex-col gap-3">
              <Field help="social.cardHeadline" label={t("admin.card.headline")} error={fe(`words.${lang}.headline`)}>
                <Input maxLength={60} value={words.headline ?? ""} placeholder={defaults?.headline ?? ""} onChange={(e) => setWords({ headline: e.target.value })} />
              </Field>
              <Field help="social.cardTagline" label={t("admin.card.tagline")} error={fe(`words.${lang}.tagline`)}>
                <Input maxLength={160} value={words.tagline ?? ""} placeholder={defaults?.tagline ?? ""} onChange={(e) => setWords({ tagline: e.target.value })} />
              </Field>
              <Field help="social.cardButton" label={t("admin.card.button")} error={fe(`words.${lang}.button`)}>
                <Input maxLength={30} value={words.button ?? ""} placeholder={defaults?.button ?? ""} onChange={(e) => setWords({ button: e.target.value })} />
              </Field>
            </div>
          </fieldset>

          <fieldset data-help-scope className="flex flex-col gap-2" data-testid="card-highlights">
            <legend className="mb-1 flex items-center gap-1 text-sm font-medium">
              {t("admin.card.highlights")} <HelpButton topic="social.cardHighlights" label={t("admin.card.highlights")} />
            </legend>
            {highlights.map((h, i) => {
              const Icon = ICONS[h.icon ?? "star"] ?? Star;
              const replace = (patch: Partial<CardHighlight>) => setHighlights(highlights.map((x, j) => (j === i ? { ...x, ...patch } : x)));
              return (
                <div key={i} className="flex items-center gap-2">
                  <Icon className="size-5 shrink-0 text-primary" aria-hidden />
                  <Select
                    className="w-40 shrink-0"
                    aria-label={t("admin.card.icon", { n: i + 1 })}
                    value={h.icon ?? "star"}
                    onChange={(e) => replace({ icon: e.target.value })}
                  >
                    {settings.icons.map((name) => (
                      <option key={name} value={name}>
                        {t(`admin.card.icons.${name}`)}
                      </option>
                    ))}
                  </Select>
                  <Input
                    dir={lang === "en" ? "ltr" : "rtl"}
                    maxLength={40}
                    aria-label={t("admin.card.highlightLabel", { n: i + 1 })}
                    aria-invalid={fe(`highlights.${i}.labels.${lang}`) ? true : undefined}
                    value={h.labels?.[lang] ?? ""}
                    placeholder={lang === "en" ? "" : (h.labels?.en ?? "")}
                    onChange={(e) => replace({ labels: { ...h.labels, [lang]: e.target.value } })}
                  />
                  <Button type="button" size="sm" variant="ghost" aria-label={t("admin.card.removeHighlight", { n: i + 1 })} onClick={() => setHighlights(highlights.filter((_, j) => j !== i))}>
                    <Trash2 className="size-4" aria-hidden />
                  </Button>
                </div>
              );
            })}
            <div className="flex flex-wrap gap-2">
              {highlights.length < 3 && (
                <Button type="button" size="sm" variant="outline" onClick={() => setHighlights([...highlights, { icon: "star", labels: {} }])}>
                  <Plus className="size-4" aria-hidden /> {t("admin.card.addHighlight")}
                </Button>
              )}
              {design.highlights != null && (
                <Button type="button" size="sm" variant="ghost" onClick={() => setHighlights(null)}>
                  {t("admin.card.builtInHighlights")}
                </Button>
              )}
            </div>
            <p className="text-xs text-muted-foreground">{t("admin.card.highlightsHint")}</p>
          </fieldset>

          <div className="flex flex-wrap gap-2">
            <Button size="sm" disabled={!dirty || save.isPending} onClick={() => save.mutate()} data-testid="card-save">
              {t("common.save")}
            </Button>
            <Button size="sm" variant="outline" disabled={!dirty || save.isPending} onClick={() => setDesign(settings.design)}>
              {t("admin.card.undo")}
            </Button>
          </div>
        </div>

        <Preview design={design} lang={lang} />
      </CardContent>
    </Card>
  );
}

const COLOUR_HELP = { primary: "social.cardPrimary", accent: "social.cardAccent" };

/** Draws the design as it stands, shortly after the last change; an older drawing is dropped when a newer one is asked for. */
function Preview({ design, lang }: { design: CardDesign; lang: Lang }) {
  const { t } = useTranslation();
  const [src, setSrc] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const key = JSON.stringify([design, lang]);
  const latest = useRef(key);

  useEffect(() => {
    latest.current = key;
    const controller = new AbortController();
    const timer = window.setTimeout(() => {
      setBusy(true);
      drawCardPreview(design, lang, controller.signal)
        .then((p) => {
          if (latest.current !== key) return;
          if (p.status === "Ready") {
            setSrc(`/api/admin/social/card/previews/${p.id}/image`);
            setError(null);
          } else setError(p.error ?? t("admin.card.previewFailed"));
        })
        .catch((e: Error) => {
          if (latest.current === key && e.name !== "AbortError") setError(e.message);
        })
        .finally(() => {
          if (latest.current === key) setBusy(false);
        });
    }, PREVIEW_DELAY_MS);
    return () => {
      window.clearTimeout(timer);
      controller.abort();
    };
  }, [key]);

  return (
    <div className="flex flex-col gap-2 lg:sticky lg:top-4 lg:self-start">
      <div className="flex items-center gap-1 text-sm font-medium">
        {t("admin.card.preview")} <HelpButton topic="social.cardPreview" label={t("admin.card.preview")} />
        <span className="ms-auto flex items-center gap-1 text-xs font-normal text-muted-foreground" aria-live="polite">
          {busy && (
            <>
              <Loader2 className="size-3 animate-spin" aria-hidden /> {t("admin.card.drawing")}
            </>
          )}
        </span>
      </div>
      {error && <Alert>{error}</Alert>}
      <div className={cn("overflow-hidden rounded-md border border-border bg-muted transition-opacity", busy && "opacity-70")}>
        {src ? (
          <img src={src} alt={t("admin.card.previewAlt")} className="block h-auto w-full" data-testid="card-preview" />
        ) : (
          <div className="flex aspect-[1200/630] items-center justify-center text-sm text-muted-foreground">{t("admin.card.drawing")}</div>
        )}
      </div>
      <p className="text-xs text-muted-foreground">{t("admin.card.previewHint")}</p>
    </div>
  );
}
