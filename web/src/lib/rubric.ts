import type { Schemas } from "@/api/client";

/** Rubric editing helpers (doc 04 §6). The server validates again; these keep the editor consistent. */

export type Criterion = Schemas["RubricCriterion"];
export type Rubric = { criteria: Criterion[]; knockout: string[] };

export const KINDS = ["skill", "years_experience", "education", "language", "certification", "custom"] as const;
export type Kind = (typeof KINDS)[number];
export const EDUCATION_LEVELS = ["HighSchool", "Diploma", "Bachelor", "Master", "PhD"] as const;
export const LANGUAGE_LEVELS = ["Basic", "Intermediate", "Professional", "Fluent", "Native"] as const;
export const WEIGHTS = [1, 2, 3, 4, 5] as const;

/** The next free id of the form c1, c2, … */
export function nextId(criteria: readonly Criterion[]): string {
  const used = new Set(criteria.map((c) => c.id));
  for (let i = 1; ; i++) if (!used.has(`c${i}`)) return `c${i}`;
}

/** A blank criterion of a kind, with only the fields that kind uses. */
export function blankCriterion(kind: Kind, id: string): Criterion {
  const base = { id, kind, importance: "nice", weight: 1 };
  switch (kind) {
    case "years_experience":
      return { ...base, min: 1 };
    case "education":
      return { ...base, minLevel: "Bachelor", fields: [] };
    case "language":
      return { ...base, value: "", minLevel: "Professional" };
    case "custom":
      return { ...base, text: "" };
    default:
      return { ...base, value: "" };
  }
}

/** Changes a criterion's kind, keeping its id, importance and weight. */
export function changeKind(c: Criterion, kind: Kind): Criterion {
  return { ...blankCriterion(kind, c.id), importance: c.importance, weight: c.weight };
}

export function updateCriterion(r: Rubric, id: string, patch: Partial<Criterion>): Rubric {
  const criteria = r.criteria.map((c) => (c.id === id ? { ...c, ...patch } : c));
  // Only "must" criteria can be knockouts.
  const knockout = r.knockout.filter((k) => criteria.find((c) => c.id === k)?.importance === "must");
  return { criteria, knockout };
}

export function removeCriterion(r: Rubric, id: string): Rubric {
  return { criteria: r.criteria.filter((c) => c.id !== id), knockout: r.knockout.filter((k) => k !== id) };
}

export function moveCriterion(r: Rubric, id: string, delta: -1 | 1): Rubric {
  const i = r.criteria.findIndex((c) => c.id === id);
  const j = i + delta;
  if (i < 0 || j < 0 || j >= r.criteria.length) return r;
  const criteria = [...r.criteria];
  [criteria[i], criteria[j]] = [criteria[j]!, criteria[i]!];
  return { ...r, criteria };
}

export function setKnockout(r: Rubric, id: string, on: boolean): Rubric {
  const c = r.criteria.find((x) => x.id === id);
  if (on && c?.importance !== "must") return r;
  const rest = r.knockout.filter((k) => k !== id);
  return { ...r, knockout: on ? [...rest, id] : rest };
}

/** "Accounting, Finance" ⇄ ["Accounting", "Finance"] */
export function parseList(text: string): string[] {
  return text
    .split(/[,،;]/)
    .map((s) => s.trim())
    .filter(Boolean);
}

/** Server errors for one criterion, keyed by field ("value", "minLevel", …). */
export function criterionErrors(fieldErrors: Record<string, string[]>, index: number): Record<string, string> {
  const prefix = `rubric.criteria[${index}]`;
  const out: Record<string, string> = {};
  for (const [key, messages] of Object.entries(fieldErrors)) {
    if (key === prefix) out[""] = messages.join(" ");
    else if (key.startsWith(`${prefix}.`)) out[key.slice(prefix.length + 1).replace(/\[\d+\]$/, "")] = messages.join(" ");
  }
  return out;
}

/** The score a fully met rubric is out of, for the summary line. */
export function totalWeight(r: Rubric): number {
  return r.criteria.reduce((sum, c) => sum + Number(c.weight ?? 1), 0);
}

export function fromServer(r: Schemas["Rubric"] | undefined): Rubric {
  return { criteria: [...(r?.criteria ?? [])], knockout: [...(r?.knockout ?? [])] };
}
