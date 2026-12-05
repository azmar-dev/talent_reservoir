import { readdirSync, readFileSync, statSync } from "node:fs";
import path from "node:path";
import { describe, expect, it } from "vitest";

// A <label> without htmlFor names its FIRST labelable descendant. With the "?" help button placed before the field,
// that is the help button: screen readers announce the wrong control and clicking the label opens help. Such labels
// must point at their control with htmlFor (found in Phase 11 by the e2e suite).

const SRC = path.resolve(import.meta.dirname, "..");

function tsxFiles(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);
    if (statSync(full).isDirectory()) return tsxFiles(full);
    return name.endsWith(".tsx") && !name.endsWith(".test.tsx") ? [full] : [];
  });
}

const CONTROL = /<(Input|Select|Textarea|Checkbox|input|select|textarea)\b/;

describe("labels and help buttons", () => {
  it("never let a nested help button take a field's label", () => {
    const offenders: string[] = [];
    for (const file of tsxFiles(SRC)) {
      const text = readFileSync(file, "utf8");
      for (const m of text.matchAll(/<label(?![^>]*htmlFor)[^>]*>([\s\S]*?)<\/label>/g)) {
        const body = m[1] ?? "";
        const help = body.indexOf("HelpButton");
        const control = body.search(CONTROL);
        if (help >= 0 && (control < 0 || help < control)) {
          offenders.push(`${path.relative(SRC, file)}:${text.slice(0, m.index).split("\n").length}`);
        }
      }
    }
    expect(offenders).toEqual([]);
  });
});
