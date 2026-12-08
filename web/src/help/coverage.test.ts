import { existsSync, readdirSync, readFileSync, statSync } from "node:fs";
import path from "node:path";
import { describe, expect, it } from "vitest";
import { helpGuides, helpPages, resolveTopic } from "./content";
import { helpPageFor } from "./pages";

// Phase 9b: every "?" in the code opens an existing help section, every help link and image resolves, and every
// field section is reachable from a "?" (or deliberately only from the page's own help, listed below).

const SRC = path.resolve(import.meta.dirname, "..");
const PUBLIC = path.resolve(SRC, "../public");

function sourceFiles(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);
    if (statSync(full).isDirectory()) return name === "help" && dir === SRC ? [] : sourceFiles(full);
    return /\.tsx?$/.test(name) && !/\.test\.tsx?$/.test(name) && !name.endsWith(".gen.ts") ? [full] : [];
  });
}

/** Topics built from a template literal, with every value the template can take. */
const TEMPLATES: Record<string, string[]> = {
  "candidate.tab-${tab}": ["overview", "cv", "documents", "applications", "emails", "notes", "activity"].map((x) => `candidate.tab-${x}`),
  'job.criterion-${name === "value" ? kind : name}': ["kind", "skill", "certification", "language", "min", "minLevel", "fields", "text", "importance", "weight"].map(
    (x) => `job.criterion-${x}`,
  ),
  "companies.${name}": ["primaryColor", "accentColor"].map((x) => `companies.${x}`),
  "candidates.facet-${name}": ["skills", "titles_normalized", "degree_fields", "languages", "location_city", "certifications", "status", "tags"].map(
    (x) => `candidates.facet-${x}`,
  ),
};

/** Sections reached through the page's Help button only: no single control on the page owns them. */
const PAGE_ONLY = new Set(["account.setup", "account.forgot", "account.lock", "account.sessions", "me.email", "me.password"]);

function usedTopics(): Set<string> {
  const topics = new Set<string>();
  for (const file of sourceFiles(SRC)) {
    const text = readFileSync(file, "utf8");
    for (const m of text.matchAll(/\b(?:help|topic)=(?:"([^"]+)"|\{`([^`]+)`\})/g)) {
      if (m[1]) topics.add(m[1]);
      else if (m[2]) {
        const expanded = TEMPLATES[m[2]];
        if (!expanded) throw new Error(`${path.relative(SRC, file)}: add the template topic \`${m[2]}\` to TEMPLATES`);
        expanded.forEach((x) => topics.add(x));
      }
    }
    // Topic maps such as `const FIELD_HELP = { primaryColor: "organization.primaryColor", … }`.
    for (const [, body] of text.matchAll(/const \w*HELP\w* = \{([^}]*)\}/g)) for (const [, topic] of (body ?? "").matchAll(/"([^"]+)"/g)) topics.add(topic!);
  }
  return topics;
}

describe("help coverage", () => {
  const topics = usedTopics();

  it("finds the topics in the code", () => {
    expect(topics.size).toBeGreaterThan(150);
  });

  it("every topic in the code opens an existing help section", () => {
    const missing = [...topics].filter((topic) => !resolveTopic(topic)?.section);
    expect(missing).toEqual([]);
  });

  it("every help section is reachable from a ? in the code or listed as page-only", () => {
    const unreachable = Object.values(helpPages).flatMap((page) =>
      page.sections.filter((s) => s.field && !topics.has(`${page.id}.${s.id}`) && !PAGE_ONLY.has(`${page.id}.${s.id}`)).map((s) => `${page.id}.${s.id}`),
    );
    expect(unreachable).toEqual([]);
  });

  it("every page of the app has help", () => {
    const routes = ["/", "/candidates", "/candidates/x", "/jobs", "/jobs/new", "/jobs/x", "/inbox/unassigned", "/me", "/login", "/login/2fa", "/accept-invite",
      ...["users", "sources", "pipeline", "backlog", "ai", "settings", "organization", "audit"].map((p) => `/admin/${p}`)];
    for (const route of routes) {
      const page = helpPageFor(route);
      expect(page, route).not.toBeNull();
      expect(helpPages[page!], route).toBeDefined();
    }
  });

  it("every link and image in the help resolves", () => {
    const problems: string[] = [];
    for (const doc of [...Object.values(helpPages), ...Object.values(helpGuides)]) {
      const text = [doc.intro, ...doc.sections.map((s) => s.body)].join("\n");
      for (const [, target] of text.matchAll(/\]\(([^)\s]+)\)/g)) {
        if (!target) continue;
        if (target.startsWith("guide:") && !helpGuides[target.slice(6)]) problems.push(`${doc.id}: ${target}`);
        else if (target.startsWith("#") && !doc.sections.some((s) => s.id === target.slice(1))) problems.push(`${doc.id}: ${target}`);
        else if (target.startsWith("/help/") && !existsSync(path.join(PUBLIC, target))) problems.push(`${doc.id}: ${target}`);
        else if (!/^(guide:|#|\/help\/|https:\/\/)/.test(target)) problems.push(`${doc.id}: ${target} (only https, guide:, # and /help/ are allowed)`);
      }
    }
    expect(problems).toEqual([]);
  });

  it("help never names an organization or product directly (rule 15)", () => {
    for (const doc of [...Object.values(helpPages), ...Object.values(helpGuides)]) {
      const text = [doc.title, doc.intro, ...doc.sections.map((s) => s.title + s.body)].join("\n");
      expect(text, doc.id).not.toMatch(/Talent Reservoir/);
      for (const [, domain] of text.matchAll(/[\w.-]+@([\w-]+(?:\.[\w-]+)+)/g)) expect(domain, doc.id).toMatch(/^example\.(com|org|test)$/);
    }
  });
});

describe("help images", () => {
  it("SVG diagrams have no script, handlers or outside references", () => {
    const dir = path.join(PUBLIC, "help/diagrams");
    for (const name of readdirSync(dir)) {
      const svg = readFileSync(path.join(dir, name), "utf8");
      expect(svg, name).not.toMatch(/<script|foreignObject|\son\w+=|href=|<image|<use|@import|url\((?!#)/i);
    }
  });
});
