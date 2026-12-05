/**
 * Help content (Phase 9b, ADR 0016): one Markdown file per page in ./en/<page>.md and one per external-setup
 * guide in ./en/guides/<id>.md, bundled at build time. Format:
 *
 *   # Page title
 *   Intro paragraphs.
 *   ## Field label {#fieldId}     ← a field section, opened by `help="<page>.<fieldId>"`
 *   ## Other heading              ← a general section (no id needed)
 *
 * `{{product}}` stands for the product name (from i18n, rule 15). No organization name, domain or address may
 * appear in content (rule 15): examples use example.com.
 */

export type HelpSection = { id: string; title: string; body: string; field: boolean };
export type HelpDoc = { id: string; title: string; intro: string; sections: HelpSection[] };

const pageFiles = import.meta.glob("./en/*.md", { query: "?raw", import: "default", eager: true }) as Record<string, string>;
const guideFiles = import.meta.glob("./en/guides/*.md", { query: "?raw", import: "default", eager: true }) as Record<string, string>;

const slug = (s: string) =>
  s
    .toLowerCase()
    .replace(/[^\p{L}\p{N}]+/gu, "-")
    .replace(/^-|-$/g, "");

export function parseDoc(id: string, source: string): HelpDoc {
  const lines = source.replace(/\r\n/g, "\n").split("\n");
  let title = id;
  const intro: string[] = [];
  const sections: HelpSection[] = [];
  let current: HelpSection | null = null;
  let inCode = false;
  for (const line of lines) {
    if (line.trim().startsWith("```")) inCode = !inCode;
    const h1 = !inCode && /^#\s+(.*)$/.exec(line);
    const h2 = !inCode && /^##\s+(.*?)(?:\s+\{#([\w-]+)\})?\s*$/.exec(line);
    if (h1 && !sections.length && title === id) {
      title = (h1[1] ?? "").trim();
    } else if (h2) {
      current = { id: h2[2] ?? slug(h2[1] ?? ""), title: (h2[1] ?? "").trim(), body: "", field: !!h2[2] };
      sections.push(current);
    } else if (current) {
      current.body += line + "\n";
    } else {
      intro.push(line);
    }
  }
  return { id, title, intro: intro.join("\n").trim(), sections: sections.map((s) => ({ ...s, body: s.body.trim() })) };
}

const fileId = (path: string) => path.replace(/^.*\//, "").replace(/\.md$/, "");

// Null-prototype maps: "constructor" or "__proto__" as an id finds nothing (security review L2).
const table = (entries: [string, HelpDoc][]): Record<string, HelpDoc> => Object.assign(Object.create(null) as Record<string, HelpDoc>, Object.fromEntries(entries));

export const helpPages = table(Object.entries(pageFiles).map(([path, src]) => [fileId(path), parseDoc(fileId(path), src)]));

export const helpGuides = table(Object.entries(guideFiles).map(([path, src]) => [fileId(path), parseDoc(fileId(path), src)]));

/** "sources.address" → the Mail sources page, scrolled to the address field. */
export function resolveTopic(topic: string): { page: HelpDoc; section?: HelpSection } | null {
  const [pageId = "", sectionId] = topic.split(".", 2);
  const page = helpPages[pageId];
  if (!page) return null;
  return { page, section: sectionId ? page.sections.find((s) => s.id === sectionId) : undefined };
}

export const withProduct = (text: string, product: string) => text.replaceAll("{{product}}", product);
