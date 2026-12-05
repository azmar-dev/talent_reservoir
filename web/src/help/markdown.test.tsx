import { render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { parseDoc } from "./content";
import { Blocks, parseBlocks } from "./markdown";

const links = { guide: vi.fn(), section: vi.fn() };

describe("help markdown", () => {
  it("parses headings, lists, tables, notes, code and images", () => {
    const blocks = parseBlocks("### Steps\n1. One\n2. Two\n\n| A | B |\n|---|---|\n| x | y |\n\n> Careful\n\n```\n# not a heading\n```\n\n![Alt](/help/x.png)");
    expect(blocks.map((b) => b.kind)).toEqual(["heading", "list", "table", "note", "code", "image"]);
  });

  it("never renders unsafe links or outside images", () => {
    const { container } = render(
      <Blocks blocks={parseBlocks("[bad](javascript:alert(1)) [plain](http://example.com) [ok](https://learn.microsoft.com/x)\n\n![x](https://evil.example/x.png)")} links={links} />,
    );
    const hrefs = [...container.querySelectorAll("a")].map((a) => a.getAttribute("href"));
    expect(hrefs).toEqual(["https://learn.microsoft.com/x", "https://evil.example/x.png"]); // an outside image is only a link
    for (const a of container.querySelectorAll("a")) expect(a.getAttribute("rel")).toBe("noopener noreferrer");
    expect(container.querySelector("img")).toBeNull();
    expect(screen.getByText(/bad/)).toBeTruthy();
  });

  it("splits a page into field and general sections, ignoring # inside code", () => {
    const doc = parseDoc("sources", "# Mail sources\nIntro.\n## Name {#name}\nText\n```\n## not a section\n```\n## How it works\nMore");
    expect(doc.title).toBe("Mail sources");
    expect(doc.sections.map((s) => [s.id, s.field])).toEqual([
      ["name", true],
      ["how-it-works", false],
    ]);
  });
});
