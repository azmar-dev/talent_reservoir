import { ArrowDown, ArrowUp, ArrowUpDown } from "lucide-react";
import { useTranslation } from "react-i18next";
import type { SortState } from "@/lib/sort";
import { cn } from "@/lib/utils";
import { Th } from "./table";

/**
 * A column header that sorts the table: a click sorts by it, a second click reverses. The arrow and aria-sort say
 * which way; screen readers hear the header as a button named after the column.
 */
export function SortableTh<K extends string>({
  column,
  label,
  sort,
  onSort,
  hint,
  className,
}: {
  column: K;
  label: string;
  sort: SortState<K>;
  onSort: (column: K) => void;
  /** What the column sorts by, when the header alone does not say (e.g. "suggestion confidence"). */
  hint?: string;
  className?: string;
}) {
  const { t } = useTranslation();
  const active = sort.by === column;
  const Icon = !active ? ArrowUpDown : sort.dir === "asc" ? ArrowUp : ArrowDown;
  return (
    <Th className={className} aria-sort={active ? (sort.dir === "asc" ? "ascending" : "descending") : "none"}>
      <button
        type="button"
        onClick={() => onSort(column)}
        title={t("sort.by", { column: hint ?? label })}
        className={cn("-mx-1 inline-flex items-center gap-1 rounded px-1 hover:text-foreground", active && "text-foreground")}
        data-testid={`sort-${column}`}
      >
        {label}
        <Icon className={cn("size-3.5", !active && "opacity-40")} aria-hidden />
      </button>
    </Th>
  );
}
