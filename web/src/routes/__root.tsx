import type { QueryClient } from "@tanstack/react-query";
import { createRootRouteWithContext, Link, Outlet } from "@tanstack/react-router";
import { useTranslation } from "react-i18next";
import { ThemeProvider } from "@/components/theme-provider";
import { HelpProvider } from "@/help/help-context";
import { HelpSidebar } from "@/help/help-sidebar";

export interface RouterContext {
  queryClient: QueryClient;
}

function RootLayout() {
  return (
    <ThemeProvider>
      <HelpProvider>
        <Outlet />
        <HelpSidebar />
      </HelpProvider>
    </ThemeProvider>
  );
}

function NotFound() {
  const { t } = useTranslation();
  return (
    <div className="mx-auto max-w-md p-10 text-center">
      <p className="mb-4">{t("errors.notFound")}</p>
      <Link to="/" className="text-sm underline">
        {t("nav.home")}
      </Link>
    </div>
  );
}

export const Route = createRootRouteWithContext<RouterContext>()({ component: RootLayout, notFoundComponent: NotFound });
