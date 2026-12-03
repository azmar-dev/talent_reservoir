import { createFileRoute } from "@tanstack/react-router";
import { useTranslation } from "react-i18next";
import { useMe } from "@/api/auth";
import { StatusPanel } from "@/components/status-panel";

// Phase 8 replaces this with the dashboard (doc 08). Admins see the system status meanwhile.
export const Route = createFileRoute("/_app/")({ component: HomePage });

function HomePage() {
  const { t } = useTranslation();
  const { data: me } = useMe();
  if (!me) return null;
  return (
    <div className="flex flex-col gap-6">
      <div>
        <h1 className="text-2xl font-semibold">{t("home.welcome", { name: me.displayName })}</h1>
        <p className="mt-1 text-sm text-muted-foreground">{t("home.intro")}</p>
      </div>
      {me.role === "Admin" && <StatusPanel />}
    </div>
  );
}
