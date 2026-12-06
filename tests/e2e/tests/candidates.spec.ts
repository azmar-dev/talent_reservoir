import { readFileSync } from "node:fs";
import { expect, test } from "@playwright/test";
import { cli, ensureOrg, onboardAdmin, ORG } from "./helpers";

// Phase 8: the reservoir search screen, a candidate profile with its CV, applications, notes, the unassigned
// inbox and a job's applicants board, on synthetic demo data (rule 8).
test("an admin searches the reservoir, filters, opens a CV, works an application and assigns an inbox CV", async ({ page }) => {
  test.setTimeout(300_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  cli("seed-demo", "--org", ORG, "--count", "60"); // once per org; later runs reuse it
  const email = `e2e-cands-${Date.now().toString(36)}@example.test`;
  await onboardAdmin(page, email, "Copper-Meadow-Lantern-82");

  // The dashboard counts the seeded CVs.
  await expect(page.getByTestId("dashboard-stats")).toContainText("Unassigned CVs");

  // Search: the demo candidates are indexed by the Worker within seconds.
  await page.getByRole("link", { name: "Candidates", exact: true }).click();
  const summary = page.getByTestId("search-summary");
  await expect(summary).toHaveText(/^\d+ results? in \d+ ms$/, { timeout: 30_000 });
  await expect.poll(async () => Number((await summary.textContent())?.split(" ")[0]), { timeout: 60_000 }).toBeGreaterThanOrEqual(60);

  // Sort choices read as words (a ":" in their keys once showed "desc" for each).
  const sortOptions = await page.locator('select[id$="-sort"]').locator("option").allTextContents();
  expect(sortOptions).toContain("Last seen");
  expect(sortOptions).not.toContain("desc");

  // Search as you type: results follow the keystrokes without a visible lag (doc 10 Phase 8).
  const box = page.getByLabel("Search candidates");
  const before = await summary.textContent();
  const started = Date.now();
  await box.pressSequentially("accountant", { delay: 30 });
  await expect(summary).not.toHaveText(before!, { timeout: 5_000 });
  await expect(page).toHaveURL(/q=accountant/);
  const lag = Date.now() - started - "accountant".length * 30;
  expect(lag).toBeLessThan(1_500);
  await expect(page.getByTestId("search-hit").first()).toContainText(/Accountant/i);

  // A skill facet narrows the results; the state is in the URL and survives a reload.
  const ifrs = page.getByTestId("facet-skills").getByLabel("IFRS");
  await ifrs.check();
  await expect(page).toHaveURL(/skills=/);
  await expect(summary).not.toHaveText(/^0 results/);
  for (const hit of await page.getByTestId("search-hit").all()) await expect(hit).toContainText("IFRS");
  await page.reload();
  await expect(page.getByTestId("facet-skills").getByLabel("IFRS")).toBeChecked();

  // Export CSV (Phase 12): the same filtered results, with contacts, as a download; formulas neutralised.
  await expect(summary).toHaveText(/^\d+ results? in \d+ ms$/);
  const shown = Number((await summary.textContent())?.split(" ")[0]);
  const download = page.waitForEvent("download");
  await page.getByRole("button", { name: "Export CSV", exact: true }).click();
  const file = await download;
  expect(file.suggestedFilename()).toMatch(/^candidates-\d{8}-\d{4}\.csv$/);
  const csv = readFileSync((await file.path())!, "utf8").replace(/^\uFEFF/, "");
  const lines = csv.split("\r\n").filter((l) => l.length > 0);
  expect(lines[0]).toMatch(/^"Code","Name","Email","Phone",/);
  expect(lines.length - 1).toBe(shown);
  for (const line of lines.slice(1)) {
    expect(line).toMatch(/^"C-\d{6,}",/);
    expect(line).toContain("IFRS");
    expect(line).not.toMatch(/(^|,)"[=+\-@]/);
  }

  // Keyboard: "/" focuses the box, Enter opens the first result.
  await page.locator("body").click({ position: { x: 5, y: 5 } });
  await page.keyboard.press("/");
  await expect(box).toBeFocused();
  await box.press("Enter");
  await expect(page.getByTestId("search-hit").first()).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(page.getByTestId("candidate-code")).toHaveText(/^C-\d{6,}$/);

  // The CV tab paints the sanitized PDF with pdf.js.
  await page.getByRole("tab", { name: "CV" }).click();
  await expect(page.getByTestId("cv-viewer").locator("canvas")).toHaveCount(1, { timeout: 20_000 });

  // Applications: the rules-only rubric was scored by the Worker; the stage changes.
  await page.getByRole("tab", { name: "Applications" }).click();
  const application = page.getByTestId("application").first();
  await expect(application).toBeVisible();
  await application.getByText("Fit breakdown", { exact: true }).click();
  await expect(application.getByTestId("fit-breakdown")).toBeVisible({ timeout: 30_000 });
  await application.getByLabel("Stage", { exact: true }).selectOption("Shortlisted");
  await expect(application.getByText("Shortlisted").first()).toBeVisible();

  // Notes.
  await page.getByRole("tab", { name: "Notes" }).click();
  await page.getByLabel("Add note").fill("Strong IFRS background; call back next week.");
  await page.getByRole("button", { name: "Add note" }).click();
  await expect(page.getByTestId("note").first()).toContainText("Strong IFRS background");

  // Activity shows what happened, without the note's text.
  await page.getByRole("tab", { name: "Activity" }).click();
  await expect(page.getByText("Note added").first()).toBeVisible();
  await expect(page.getByText("Stage changed").first()).toBeVisible();

  // The unassigned inbox: assign one CV to a demo job.
  await page.getByRole("link", { name: "Unassigned", exact: true }).click();
  await page.getByTestId("inbox-filter-Live").click(); // historical mail (backlog spec) has its own tab
  await expect(page).toHaveURL(/filter=Live/);
  const row = page.getByTestId("inbox-row").first();
  await expect(row).toBeVisible();
  const name = await row.getByRole("link").first().textContent();
  const rows = await page.getByTestId("inbox-row").count();
  const job = await row.locator("option", { hasText: "Software Engineer (demo)" }).first().getAttribute("value");
  await row.getByRole("combobox").selectOption(job!);
  await row.getByRole("button", { name: "Assign" }).click();
  await expect(page.getByTestId("inbox-row")).toHaveCount(rows - 1);

  // ...and it is on that job's applicants board.
  await page.getByRole("link", { name: "Home", exact: true }).click();
  await page.getByRole("link", { name: "Software Engineer (demo)" }).first().click();
  const board = page.getByTestId("applicants-board");
  await expect(board).toBeVisible();
  await expect(board.getByText(name!).first()).toBeVisible();
});
