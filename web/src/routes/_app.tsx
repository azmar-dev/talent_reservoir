import { useMutation, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link, Outlet, redirect, useNavigate } from "@tanstack/react-router";
import { useTranslation } from "react-i18next";
import { meQuery, onAuthChanged, useMe } from "@/api/auth";
import { api, call } from "@/api/client";
import { StepUpProvider } from "@/components/step-up";
import { useTheme } from "@/components/theme-provider";
import { Button } from "@/components/ui/button";
import { PageHelpButton } from "@/help/help-sidebar";
import { SourceNotice } from "@/components/source-notice";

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

function AppLayout() {
  const { t } = useTranslation();
  const { data: me } = useMe();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const { branding, headerLogo } = useTheme();
  const logout = useMutation({
    mutationFn: () => call(() => api.POST("/api/auth/logout")),
    // Only leave the page once the server has ended the session (a failed request must not look like a sign-out).
    onSuccess: async () => {
      await onAuthChanged(queryClient);
      await navigate({ to: "/login" });
    },
  });
  if (!me) return null;

  // Colours, fonts and logos come from the organization's settings via ThemeProvider (rule 15, ADR 0007).
  const isAdmin = me.role === "Admin";
  const brandHeader = branding?.headerStyle === "brand";
  const name = branding?.displayName ?? me.organization.displayName;
  const navLink = brandHeader
    ? "rounded-md border-b-2 border-transparent px-3 py-1.5 text-sm text-brand-foreground/85 hover:text-brand-foreground hover:bg-brand-foreground/10 [&.active]:border-accent [&.active]:text-brand-foreground [&.active]:font-medium"
    : "rounded-md border-b-2 border-transparent px-3 py-1.5 text-sm hover:bg-muted [&.active]:border-accent [&.active]:font-medium";

  return (
    <StepUpProvider>
      <div className="min-h-dvh">
        <a href="#main" className="sr-only focus:not-sr-only focus:absolute focus:start-2 focus:top-2 focus:rounded focus:bg-background focus:p-2">
          {t("nav.skip")}
        </a>
        <header className={brandHeader ? "bg-brand text-brand-foreground" : "border-b border-border"}>
          <div className="mx-auto flex max-w-6xl flex-wrap items-center gap-2 px-6 py-3">
            <Link to="/" className="me-4 flex items-center gap-3 leading-tight">
              {headerLogo ? (
                <img src={headerLogo} alt={name} className="h-8 max-w-48 object-contain" />
              ) : (
                <span className="font-heading font-semibold">{name}</span>
              )}
              <span className={brandHeader ? "text-xs text-brand-foreground/75" : "text-xs text-muted-foreground"}>{t("product.name")}</span>
            </Link>
            <nav className="flex flex-1 flex-wrap items-center gap-1" aria-label={t("nav.home")}>
              <Link to="/" className={navLink} activeOptions={{ exact: true }}>
                {t("nav.home")}
              </Link>
              <Link to="/candidates" className={navLink}>
                {t("nav.candidates")}
              </Link>
              <Link to="/jobs" className={navLink}>
                {t("nav.jobs")}
              </Link>
              {(isAdmin || me.role === "Recruiter") && (
                <Link to="/inbox/unassigned" className={navLink}>
                  {t("nav.inbox")}
                </Link>
              )}
              {isAdmin && (
                <>
                  <Link to="/admin/users" className={navLink}>
                    {t("nav.users")}
                  </Link>
                  <Link to="/admin/sources" className={navLink}>
                    {t("nav.sources")}
                  </Link>
                  <Link to="/admin/email" className={navLink}>
                    {t("nav.email")}
                  </Link>
                  <Link to="/admin/blocked-senders" className={navLink}>
                    {t("nav.blocked")}
                  </Link>
                  <Link to="/admin/pipeline" className={navLink}>
                    {t("nav.pipeline")}
                  </Link>
                  <Link to="/admin/backlog" className={navLink}>
                    {t("nav.backlog")}
                  </Link>
                  <Link to="/admin/ai" className={navLink}>
                    {t("nav.ai")}
                  </Link>
                  <Link to="/admin/social" className={navLink}>
                    {t("nav.social")}
                  </Link>
                  <Link to="/admin/storage" className={navLink}>
                    {t("nav.storage")}
                  </Link>
                  <Link to="/admin/settings" className={navLink}>
                    {t("nav.settings")}
                  </Link>
                  <Link to="/admin/organization" className={navLink}>
                    {t("nav.organization")}
                  </Link>
                  <Link to="/admin/companies" className={navLink}>
                    {t("nav.companies")}
                  </Link>
                  <Link to="/admin/audit" className={navLink}>
                    {t("nav.audit")}
                  </Link>
                </>
              )}
            </nav>
            <PageHelpButton className={brandHeader ? "text-brand-foreground hover:bg-brand-foreground/10" : undefined} />
            <Link to="/me" className={navLink}>
              {me.displayName}
            </Link>
            <Button
              variant="ghost"
              size="sm"
              className={brandHeader ? "text-brand-foreground hover:bg-brand-foreground/10" : undefined}
              onClick={() => logout.mutate()}
              disabled={logout.isPending}
            >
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
        <footer className="mx-auto max-w-6xl px-6 pb-6">
          <SourceNotice />
        </footer>
      </div>
    </StepUpProvider>
  );
}
