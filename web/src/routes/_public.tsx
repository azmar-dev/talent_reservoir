import { createFileRoute, Outlet } from "@tanstack/react-router";
import { useTranslation } from "react-i18next";

/** Centered card layout for sign-in and link pages. */
export const Route = createFileRoute("/_public")({
  component: function PublicLayout() {
    const { t } = useTranslation();
    return (
      <div className="flex min-h-dvh flex-col items-center justify-center bg-muted px-4 py-10">
        <p className="mb-6 text-lg font-semibold">{t("product.name")}</p>
        <main className="w-full max-w-md rounded-lg border border-border bg-background p-6 shadow-sm">
          <Outlet />
        </main>
      </div>
    );
  },
});
