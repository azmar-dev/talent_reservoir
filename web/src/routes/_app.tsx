import { useMutation, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link, Outlet, redirect, useNavigate } from "@tanstack/react-router";
import type { CSSProperties } from "react";
import { useTranslation } from "react-i18next";
import { meQuery, onAuthChanged, useMe } from "@/api/auth";
import { api, call } from "@/api/client";
import { StepUpProvider } from "@/components/step-up";
import { Button } from "@/components/ui/button";

/** Every page behind sign-in. Unenrolled users can only finish authenticator setup (doc 06 §1). */
export const Route = createFileRoute("/_app")({
  beforeLoad: async ({ context, location }) => {
    const me = await context.queryClient.fetchQuery(meQuery);
    if (!me) throw redirect({ to: "/login", search: { redirect: location.href } });
    if (!me.mfaEnrolled) throw redirect({ to: "/setup-2fa" });
    return { me };
  },
  component: AppLayout,
});

const HEX = /^#[0-9a-fA-F]{6}$/;

function AppLayout() {
  const { t } = useTranslation();
  const { data: me } = useMe();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const logout = useMutation({
    mutationFn: () => call(() => api.POST("/api/auth/logout")),
    // Only leave the page once the server has ended the session (a failed request must not look like a sign-out).
    onSuccess: async () => {
      await onAuthChanged(queryClient);
      await navigate({ to: "/login" });
    },
  });
  if (!me) return null;

  // Organization branding from settings (CLAUDE.md rule 15): never hard-coded.
  const brand = me.organization.primaryColor && HEX.test(me.organization.primaryColor) ? me.organization.primaryColor : undefined;
  const style = { ...(brand ? { "--color-primary": brand } : {}), ...(me.organization.fontFamily ? { fontFamily: me.organization.fontFamily } : {}) } as CSSProperties;
  const isAdmin = me.role === "Admin";
  const navLink = "rounded-md px-3 py-1.5 text-sm hover:bg-muted [&.active]:bg-muted [&.active]:font-medium";

  return (
    <StepUpProvider>
      <div className="min-h-dvh" style={style}>
        <a href="#main" className="sr-only focus:not-sr-only focus:absolute focus:start-2 focus:top-2 focus:rounded focus:bg-background focus:p-2">
          {t("nav.skip")}
        </a>
        <header className="border-b border-border">
          <div className="mx-auto flex max-w-6xl flex-wrap items-center gap-2 px-6 py-3">
            <Link to="/" className="me-4 flex flex-col leading-tight">
              <span className="font-semibold text-primary">{me.organization.displayName}</span>
              <span className="text-xs text-muted-foreground">{t("product.name")}</span>
            </Link>
            <nav className="flex flex-1 flex-wrap items-center gap-1" aria-label={t("nav.home")}>
              <Link to="/" className={navLink} activeOptions={{ exact: true }}>
                {t("nav.home")}
              </Link>
              {isAdmin && (
                <>
                  <Link to="/admin/users" className={navLink}>
                    {t("nav.users")}
                  </Link>
                  <Link to="/admin/organization" className={navLink}>
                    {t("nav.organization")}
                  </Link>
                  <Link to="/admin/audit" className={navLink}>
                    {t("nav.audit")}
                  </Link>
                </>
              )}
            </nav>
            <Link to="/me" className={navLink}>
              {me.displayName}
            </Link>
            <Button variant="ghost" size="sm" onClick={() => logout.mutate()} disabled={logout.isPending}>
              {t("nav.signOut")}
            </Button>
            {logout.isError && (
              <p role="alert" className="w-full text-end text-sm text-danger">
                {t("errors.signOutFailed")}
              </p>
            )}
          </div>
        </header>
        <main id="main" className="mx-auto max-w-6xl px-6 py-8">
          <Outlet />
        </main>
      </div>
    </StepUpProvider>
  );
}
