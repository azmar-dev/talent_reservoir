import { useMutation } from "@tanstack/react-query";
import { createFileRoute, Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useRef } from "react";
import { useTranslation } from "react-i18next";
import { api, call } from "@/api/client";
import { Alert } from "@/components/ui/alert";

type CallbackSearch = { code?: string; state?: string; error?: string };

/**
 * Facebook or LinkedIn send the browser back here after sign-in (ADR 0017). The session cookie is SameSite=Strict,
 * so this page posts the code and state to the API from our own origin; the API checks them and the Worker exchanges
 * the code. The code is dropped from the address bar at once.
 */
export const Route = createFileRoute("/_app/admin/social_/callback/$channel")({
  validateSearch: (raw: Record<string, unknown>): CallbackSearch => ({
    code: typeof raw.code === "string" ? raw.code : undefined,
    state: typeof raw.state === "string" ? raw.state : undefined,
    error: typeof raw.error === "string" ? raw.error : undefined,
  }),
  component: SocialCallback,
});

function SocialCallback() {
  const { t } = useTranslation();
  const { channel } = Route.useParams();
  const search = Route.useSearch();
  const navigate = useNavigate();
  const sent = useRef(false);
  const complete = useMutation({
    mutationFn: (body: { state: string; code: string | null; error: string | null }) =>
      call(() => api.POST("/api/admin/social/{channel}/callback", { params: { path: { channel } }, body })),
    onSuccess: () => void navigate({ to: "/admin/social", replace: true }),
  });

  useEffect(() => {
    if (sent.current) return;
    sent.current = true;
    const { code, state, error } = search;
    window.history.replaceState(null, "", window.location.pathname); // no code in history
    if (state) complete.mutate({ state, code: code ?? null, error: error ?? null });
  }, [search, complete]);

  return (
    <div className="flex flex-col gap-4">
      <h1 className="text-2xl font-semibold">{t("admin.social.title")}</h1>
      {!search.state && !complete.isPending && <Alert>{t("admin.social.callbackMissing")}</Alert>}
      {complete.isPending && <p className="text-sm text-muted-foreground">{t("admin.social.finishing")}</p>}
      {complete.isError && <Alert>{complete.error.message}</Alert>}
      <Link to="/admin/social" className="text-sm underline">
        {t("admin.social.back")}
      </Link>
    </div>
  );
}
