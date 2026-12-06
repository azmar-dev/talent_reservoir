import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { fetchSystemInfo } from "@/api/health";
import { cn } from "@/lib/utils";

const LICENSE_URL = "https://www.gnu.org/licenses/agpl-3.0.html";

/**
 * The AGPL-3.0 notices every user sees (ADR 0023): the product is free software without warranty, and its source is
 * offered (§13 for network users; §5(d) appropriate legal notices).
 */
export function SourceNotice({ className }: { className?: string }) {
  const { t } = useTranslation();
  const info = useQuery({ queryKey: ["system-info"], queryFn: ({ signal }) => fetchSystemInfo(signal), staleTime: Infinity, retry: false });
  const sourceUrl = info.data?.sourceUrl;
  return (
    <p className={cn("text-xs text-muted-foreground", className)} data-testid="source-notice">
      {t("legal.freeSoftware", { product: t("product.name") })}{" "}
      <a className="underline underline-offset-2 hover:text-foreground" href={LICENSE_URL} target="_blank" rel="noreferrer noopener">
        {t("legal.license")}
      </a>
      {sourceUrl && (
        <>
          {" · "}
          <a className="underline underline-offset-2 hover:text-foreground" href={sourceUrl} target="_blank" rel="noreferrer noopener">
            {t("legal.source")}
          </a>
        </>
      )}
    </p>
  );
}
