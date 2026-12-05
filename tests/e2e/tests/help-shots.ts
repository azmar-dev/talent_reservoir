import path from "node:path";
import type { Locator, Page } from "@playwright/test";

/** Where help screenshots go: served by the app from /help/screens (Phase 9b). */
export const SCREENS = path.resolve(import.meta.dirname, "../../../web/public/help/screens");

/** Numbered markers on elements, so help text can say "② Test connection". Removed by `clearMarks`. */
export async function mark(page: Page, targets: Locator[]) {
  for (const [i, target] of targets.entries()) {
    const box = await target.boundingBox();
    if (!box) continue;
    await page.evaluate(
      ({ x, y, w, h, n }) => {
        const outline = document.createElement("div");
        outline.dataset.helpMark = "";
        Object.assign(outline.style, {
          position: "absolute", left: `${x - 4 + scrollX}px`, top: `${y - 4 + scrollY}px`, width: `${w + 8}px`, height: `${h + 8}px`,
          border: "3px solid #ea580c", borderRadius: "8px", zIndex: "9999", pointerEvents: "none",
        });
        const badge = document.createElement("div");
        badge.dataset.helpMark = "";
        badge.textContent = String(n);
        Object.assign(badge.style, {
          position: "absolute", left: `${x - 16 + scrollX}px`, top: `${y - 16 + scrollY}px`, width: "26px", height: "26px", borderRadius: "50%",
          background: "#ea580c", color: "#fff", font: "700 14px/26px sans-serif", textAlign: "center", zIndex: "10000", pointerEvents: "none",
        });
        document.body.append(outline, badge);
      },
      { x: box.x, y: box.y, w: box.width, h: box.height, n: i + 1 },
    );
  }
}

export const clearMarks = (page: Page) => page.evaluate(() => document.querySelectorAll("[data-help-mark]").forEach((e) => e.remove()));

export async function shot(page: Page, target: Locator | Page, name: string) {
  // Screenshots are committed: only ever from the local synthetic stack and its e2e org (rules 8, 9, 15; review L3).
  const host = new URL(page.url()).hostname;
  if (!["127.0.0.1", "localhost", "::1", "[::1]"].includes(host)) throw new Error(`Help screenshots are taken only from the local stack, not ${host}`);
  const emails = (await page.content()).match(/[\w.+-]+@[\w-]+(\.[\w-]+)+/g) ?? [];
  const real = emails.filter((e) => !/@example\.(com|org|test)$/.test(e));
  if (real.length > 0) throw new Error(`Not synthetic data on the page: ${real.length} address(es) outside example domains`);
  const file = path.join(SCREENS, `${name}.png`);
  const box = "boundingBox" in target ? await target.boundingBox() : null;
  if (box) {
    // A margin, so the numbered markers just outside the element are not cut off.
    const m = 20;
    await page.screenshot({ path: file, animations: "disabled", fullPage: true, clip: { x: Math.max(0, box.x - m), y: Math.max(0, box.y - m), width: box.width + 2 * m, height: box.height + 2 * m } });
  } else await target.screenshot({ path: file, animations: "disabled" });
  await clearMarks(page);
}
