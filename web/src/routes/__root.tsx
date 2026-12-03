import type { QueryClient } from "@tanstack/react-query";
import { createRootRouteWithContext, Link, Outlet } from "@tanstack/react-router";
import { useEffect } from "react";
import { useTranslation } from "react-i18next";

export interface RouterContext {
  queryClient: QueryClient;
}

function RootLayout() {
  const { t } = useTranslation();
  useEffect(() => {
    document.title = t("product.name");
  }, [t]);
  return <Outlet />;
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
