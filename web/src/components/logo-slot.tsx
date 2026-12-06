import { useMutation, useQueryClient } from "@tanstack/react-query";
import { useRef, useState } from "react";
import { useTranslation } from "react-i18next";
import { uploadFile, type Schemas } from "@/api/client";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";

const MAX_IMAGE_BYTES = 5 * 1024 * 1024;
const IMAGE_TYPES = ["image/png", "image/jpeg", "image/webp"];

/**
 * One image slot (light logo, dark logo or icon) of the group or of a company: preview, upload, remove, and the
 * scan-and-convert status while the Worker processes a new file (ADR 0007, 0026).
 */
export function LogoSlot({
  slot,
  state,
  uploadUrl,
  remove: removeImage,
  queryKey,
}: {
  slot: "logo-light" | "logo-dark" | "icon";
  state: Schemas["BrandingImageSlot"] | undefined;
  uploadUrl: string;
  remove: () => Promise<unknown>;
  queryKey: readonly unknown[];
}) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const input = useRef<HTMLInputElement>(null);
  const [error, setError] = useState<string | null>(null);
  const refresh = () => queryClient.invalidateQueries({ queryKey });
  const upload = useMutation({
    mutationFn: (file: File) => uploadFile(uploadUrl, file),
    onSuccess: refresh,
    onError: (e) => setError(e.message),
  });
  const remove = useMutation({
    mutationFn: removeImage,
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
