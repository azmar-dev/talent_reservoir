/** A list's order: which column, which way. Empty values always come last, in both directions. */
export type SortDir = "asc" | "desc";
export interface SortState<K extends string> {
  by: K;
  dir: SortDir;
}

/**
 * The order after a click on a column header: the same column flips; another column starts in its natural direction
 * (text A→Z; dates and numbers newest or largest first), given by `firstDir`.
 */
export function nextSort<K extends string>(current: SortState<K>, column: K, firstDir: (column: K) => SortDir): SortState<K> {
  return current.by === column ? { by: column, dir: current.dir === "asc" ? "desc" : "asc" } : { by: column, dir: firstDir(column) };
}

const collator = new Intl.Collator(undefined, { sensitivity: "base", numeric: true });

/** Compares two cell values: text by the reader's language (case-insensitive, numbers by value), then numbers, dates. */
export function compareValues(a: string | number | boolean | null | undefined, b: string | number | boolean | null | undefined): number {
  if (typeof a === "string" && typeof b === "string") return collator.compare(a, b);
  return Number(a) - Number(b);
}

/** A sorted copy of rows; rows whose value is null, undefined or "" go last whatever the direction. */
export function sortRows<T>(rows: readonly T[], value: (row: T) => string | number | boolean | null | undefined, dir: SortDir): T[] {
  const empty = (v: unknown) => v === null || v === undefined || v === "";
  return [...rows].sort((x, y) => {
    const a = value(x);
    const b = value(y);
    if (empty(a) || empty(b)) return empty(a) === empty(b) ? 0 : empty(a) ? 1 : -1;
    const c = compareValues(a, b);
    return dir === "asc" ? c : -c;
  });
}
