import { createFileRoute, Outlet } from "@tanstack/react-router";
import { useTranslation } from "react-i18next";
import { useTheme } from "@/components/theme-provider";
import { PageHelpButton } from "@/help/help-sidebar";
import { SourceNotice } from "@/components/source-notice";

/** Centered card layout for sign-in and link pages, branded with the organization's logo (ADR 0007). */
export const Route = createFileRoute("/_public")({
  component: function PublicLayout() {
    const { t } = useTranslation();
    const { branding, pageLogo } = useTheme();
    const name = branding?.displayName;
    return (
      <div className="flex min-h-dvh flex-col items-center justify-center bg-muted px-4 py-10">
        <header className="mb-6 flex flex-col items-center gap-1 text-center">
          {pageLogo ? (
            <img src={pageLogo} alt={name ?? ""} className="max-h-16 max-w-72 object-contain" />
          ) : (
            name && <p className="font-heading text-xl font-semibold">{name}</p>
          )}
          <p className={pageLogo || name ? "text-sm text-muted-foreground" : "font-heading text-lg font-semibold"}>{t("product.name")}</p>
        </header>
        <main className="w-full max-w-md rounded-lg border border-border bg-background p-6 shadow-sm">
          <Outlet />
        </main>
        <PageHelpButton className="mt-3 text-muted-foreground" />
        <footer className="mt-6 max-w-md text-center">
          <SourceNotice />
        </footer>
      </div>
    );
  },
});
