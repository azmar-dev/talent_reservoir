import { Fragment, type ReactNode } from "react";

/**
 * A small Markdown renderer for help content (Phase 9b, ADR 0016). It builds React elements only: no HTML is
 * parsed or injected, so content can never run script. Supported: ### / #### headings, paragraphs, - and 1. lists,
 * > notes, ``` code blocks, | tables |, ![images](/help/...), [links](https://…), [guides](guide:id),
 * [sections](#id), **bold**, *italic* and `code`. Images must live under /help/ (served by the app itself).
 */

export type Block =
  | { kind: "heading"; level: 3 | 4; text: string }
  | { kind: "paragraph"; text: string }
  | { kind: "list"; ordered: boolean; items: string[] }
  | { kind: "note"; text: string }
  | { kind: "code"; text: string }
  | { kind: "table"; header: string[]; rows: string[][] }
  | { kind: "image"; src: string; alt: string };

const IMAGE = /^!\[([^\]]*)\]\((\/help\/(?:[\w-]+\/)*[\w-]+\.(?:svg|png))\)$/; // no '..', no query

export function parseBlocks(source: string): Block[] {
  const lines = source.replace(/\r\n/g, "\n").split("\n");
  const blocks: Block[] = [];
  let i = 0;
  const para: string[] = [];
  const flush = () => {
    if (para.length) blocks.push({ kind: "paragraph", text: para.join(" ") });
    para.length = 0;
  };
  while (i < lines.length) {
    const trimmed = (lines[i] ?? "").trim();
    if (trimmed.startsWith("```")) {
      flush();
      const code: string[] = [];
      i++;
      while (i < lines.length && !(lines[i] ?? "").trim().startsWith("```")) code.push(lines[i++] ?? "");
      blocks.push({ kind: "code", text: code.join("\n") });
      i++;
      continue;
    }
    if (trimmed === "") {
      flush();
      i++;
      continue;
    }
    const heading = /^(#{3,4})\s+(.*)$/.exec(trimmed);
    if (heading) {
      flush();
      blocks.push({ kind: "heading", level: (heading[1] ?? "").length as 3 | 4, text: heading[2] ?? "" });
      i++;
      continue;
    }
    const image = IMAGE.exec(trimmed);
    if (image) {
      flush();
      blocks.push({ kind: "image", alt: image[1] ?? "", src: image[2] ?? "" });
      i++;
      continue;
    }
    if (trimmed.startsWith(">")) {
      flush();
      const note: string[] = [];
      while (i < lines.length && (lines[i] ?? "").trim().startsWith(">")) note.push((lines[i++] ?? "").trim().replace(/^>\s?/, ""));
      blocks.push({ kind: "note", text: note.join(" ") });
      continue;
    }
    if (trimmed.startsWith("|")) {
      flush();
      const rows: string[][] = [];
      while (i < lines.length && (lines[i] ?? "").trim().startsWith("|")) {
        const cells = (lines[i++] ?? "").trim().replace(/^\||\|$/g, "").split("|").map((c) => c.trim());
        if (!cells.every((c) => /^:?-{2,}:?$/.test(c))) rows.push(cells);
      }
      blocks.push({ kind: "table", header: rows[0] ?? [], rows: rows.slice(1) });
      continue;
    }
    const bullet = /^([-*]|\d+\.)\s+(.*)$/.exec(trimmed);
    if (bullet) {
      flush();
      const ordered = /\d/.test(bullet[1] ?? "");
      const items: string[] = [];
      while (i < lines.length) {
        const line = lines[i] ?? "";
        const m = /^([-*]|\d+\.)\s+(.*)$/.exec(line.trim());
        if (m && /\d/.test(m[1] ?? "") === ordered) {
          items.push(m[2] ?? "");
          i++;
        } else if (line.startsWith("   ") && line.trim() !== "" && items.length) {
          items[items.length - 1] += " " + line.trim(); // a wrapped item
          i++;
        } else break;
      }
      blocks.push({ kind: "list", ordered, items });
      continue;
    }
    para.push(trimmed);
    i++;
  }
  flush();
  return blocks;
}

export type LinkHandler = { guide: (id: string) => void; section: (id: string) => void };

const INLINE = /(\*\*[^*]+\*\*|\*[^*\s][^*]*\*|`[^`]+`|\[[^\]]+\]\([^)\s]+\))/g;

export function Inline({ text, links }: { text: string; links: LinkHandler }) {
  const parts = text.split(INLINE).filter((p) => p !== "");
  return (
    <>
      {parts.map((part, i) => {
        if (part.startsWith("**") && part.endsWith("**")) return <strong key={i}>{part.slice(2, -2)}</strong>;
        if (part.startsWith("`") && part.endsWith("`"))
          return (
            <code key={i} className="rounded bg-background px-1 py-0.5 font-mono text-[0.85em]">
              {part.slice(1, -1)}
            </code>
          );
        if (part.startsWith("*") && part.endsWith("*") && part.length > 2) return <em key={i}>{part.slice(1, -1)}</em>;
        const link = /^\[([^\]]+)\]\(([^)\s]+)\)$/.exec(part);
        if (link) return <HelpLink key={i} label={link[1] ?? ""} href={link[2] ?? ""} links={links} />;
        return <Fragment key={i}>{part}</Fragment>;
      })}
    </>
  );
}

function HelpLink({ label, href, links }: { label: string; href: string; links: LinkHandler }) {
  const cls = "text-primary underline underline-offset-2 hover:no-underline";
  if (/^guide:[\w-]+$/.test(href))
    return (
      <button type="button" className={cls} onClick={() => links.guide(href.slice(6))}>
        {label}
      </button>
    );
  if (href.startsWith("#"))
    return (
      <button type="button" className={cls} onClick={() => links.section(href.slice(1))}>
        {label}
      </button>
    );
  if (/^https:\/\/[\w.-]+(\/[^\s]*)?$/.test(href))
    return (
      <a href={href} target="_blank" rel="noopener noreferrer" className={cls}>
        {label}
        <span aria-hidden> ↗</span>
      </a>
    );
  return <>{label}</>; // anything else (http:, javascript:, data:) is shown as text, never as a link
}

export function Blocks({ blocks, links }: { blocks: Block[]; links: LinkHandler }): ReactNode {
  return blocks.map((b, i) => {
    switch (b.kind) {
      case "heading":
        return b.level === 3 ? (
          <h4 key={i} className="mt-4 text-sm font-semibold">
            <Inline text={b.text} links={links} />
          </h4>
        ) : (
          <h5 key={i} className="mt-3 text-sm font-medium text-muted-foreground">
            <Inline text={b.text} links={links} />
          </h5>
        );
      case "paragraph":
        return (
          <p key={i} className="mt-2">
            <Inline text={b.text} links={links} />
          </p>
        );
      case "list": {
        const Tag = b.ordered ? "ol" : "ul";
        return (
          <Tag key={i} className={`mt-2 flex flex-col gap-1 ps-5 ${b.ordered ? "list-decimal" : "list-disc"}`}>
            {b.items.map((item, j) => (
              <li key={j}>
                <Inline text={item} links={links} />
              </li>
            ))}
          </Tag>
        );
      }
      case "note":
        return (
          <p key={i} className="mt-3 rounded-md border-s-4 border-warning bg-background/70 p-3">
            <Inline text={b.text} links={links} />
          </p>
        );
      case "code":
        return (
          <pre key={i} dir="ltr" className="mt-2 overflow-x-auto rounded-md bg-background p-3 font-mono text-xs leading-relaxed">
            {b.text}
          </pre>
        );
      case "table":
        return (
          <div key={i} className="mt-2 overflow-x-auto">
            <table className="w-full border-collapse text-xs">
              <thead>
                <tr>
                  {b.header.map((h, j) => (
                    <th key={j} className="border-b border-border p-1.5 text-start font-medium">
                      <Inline text={h} links={links} />
                    </th>
                  ))}
                </tr>
              </thead>
              <tbody>
                {b.rows.map((row, j) => (
                  <tr key={j}>
                    {row.map((cell, k) => (
                      <td key={k} className="border-b border-border p-1.5 align-top">
                        <Inline text={cell} links={links} />
                      </td>
                    ))}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        );
      case "image":
        return (
          <figure key={i} className="mt-3">
            <img
              src={b.src}
              alt={b.alt}
              loading="lazy"
              className="w-full rounded-md border border-border"
              onError={(e) => {
                const figure = e.currentTarget.closest("figure"); // not generated yet: show nothing rather than a broken image
                if (figure) figure.hidden = true;
              }}
            />
            {b.alt && <figcaption className="mt-1 text-xs text-muted-foreground">{b.alt}</figcaption>}
          </figure>
        );
    }
  });
}
