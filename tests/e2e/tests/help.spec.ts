import { expect, test } from "@playwright/test";
import { cli, ensureOrg, onboardAdmin, ORG } from "./helpers";
import { mark, shot } from "./help-shots";

// Phase 9b: the "?" beside a field opens the help sidebar at that field; the sidebar is at most half the page wide,
// links to step-by-step guides, and Esc gives focus back. With HELP_SCREENS=1 it also regenerates the screenshots
// the help pages show (web/public/help/screens), on synthetic data only (rule 8).
const screens = !!process.env.HELP_SCREENS;
if (screens && ORG !== "e2e") throw new Error("HELP_SCREENS runs only against the e2e org (synthetic data)");

test("the help sidebar explains each field and links to the setup guides", async ({ page }) => {
  test.setTimeout(300_000);
  await page.setViewportSize({ width: 1280, height: 860 });
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  cli("seed-backlog", "--org", ORG, "--count", "300"); // a disabled historical source to show on the page
  await onboardAdmin(page, `e2e-help-${Date.now().toString(36)}@example.test`, "Lantern-Orchard-Velvet-63");

  await page.getByRole("link", { name: "Mail sources", exact: true }).click();
  await expect(page.getByTestId("mail-source").first()).toBeVisible();
  if (screens) {
    const card = page.getByTestId("mail-source").first();
    await mark(page, [card.getByRole("button", { name: "Test connection" }), card.getByRole("button", { name: /^(Enable|Disable)$/ })]);
    await shot(page, card, "sources-list"); // one card: other e2e runs leave more sources behind
  }

  // The page's Help button opens help for the page.
  await page.getByTestId("page-help").click();
  const sidebar = page.getByTestId("help-sidebar");
  await expect(sidebar.getByRole("heading", { name: "Mail sources", level: 2 })).toBeFocused();
  const width = (await sidebar.boundingBox())!.width;
  expect(width).toBeLessThanOrEqual(1280 / 2 + 1);
  await page.keyboard.press("Escape");
  await expect(sidebar).toBeHidden();
  await expect(page.getByTestId("page-help")).toBeFocused();

  // A field's "?" opens the sidebar at that field, highlighted, without leaving the form.
  await page.getByRole("button", { name: "Add a mailbox" }).click();
  const form = page.locator("form").first();
  if (screens) {
    await mark(page, [form.getByLabel("Directory (tenant) ID"), form.getByLabel("Application (client) ID")]);
    await shot(page, form, "sources-form");
  }
  await form.getByRole("button", { name: "Help: Mailbox address" }).click();
  const section = sidebar.locator("[data-help-section=address]");
  await expect(section).toBeFocused();
  await expect(section).toContainText("Exchange Online mailbox");
  // Another "?" switches the topic; a click outside closes the help and leaves focus where the person clicked.
  await form.getByRole("button", { name: "Help: App registration" }).click();
  await expect(sidebar.locator("[data-help-section=credentials]")).toBeFocused();
  await page.getByRole("heading", { level: 1 }).first().click({ position: { x: 5, y: 5 } }); // the page, beside the help
  await expect(sidebar).toBeHidden();
  await expect(sidebar.getByRole("heading")).toHaveCount(0); // focus was not pulled back to the "?"
  await expect(form.getByRole("button", { name: "Help: App registration" })).not.toBeFocused();
  await form.getByLabel("Mailbox address").fill("careers@example.com");
  await expect(form.getByLabel("Mailbox address")).toHaveValue("careers@example.com");

  // From a field to the step-by-step guide, and back.
  await form.getByRole("button", { name: "Help: App registration" }).click();
  await sidebar.locator("[data-help-section=credentials]").getByRole("button", { name: "Microsoft 365 mailbox guide" }).click();
  await expect(sidebar.getByRole("heading", { name: "Connect a Microsoft 365 mailbox", level: 2 })).toBeVisible();
  await expect(sidebar).toContainText("New-ManagementRoleAssignment");
  await expect(sidebar.locator("img[src='/help/diagrams/m365-flow.svg']").first()).toBeVisible();
  const external = sidebar.getByRole("link", { name: /Microsoft Entra admin center/ });
  await expect(external).toHaveAttribute("target", "_blank");
  await expect(external).toHaveAttribute("rel", "noopener noreferrer");
  await sidebar.getByRole("button", { name: "Back" }).click();
  await expect(sidebar.getByRole("heading", { name: "Mail sources", level: 2 })).toBeVisible();
  await sidebar.getByRole("button", { name: "Close help" }).click();
  await expect(sidebar).toBeHidden();
  await expect(form.getByRole("button", { name: "Help: App registration" })).toBeFocused();

  // Going to another page closes it.
  await page.getByTestId("page-help").click();
  await expect(sidebar).toBeVisible();
  await page.goBack();
  await expect(sidebar).toBeHidden();
});

/** Every visible input, select and textarea has a "?" beside it (in its own label or field) or sits in a block whose "?" explains it. */
async function auditHelp(page: import("@playwright/test").Page, where: string) {
  await page.waitForLoadState("networkidle");
  const uncovered = await page.evaluate(() => {
    const controls = [...document.querySelectorAll<HTMLElement>("main input, main select, main textarea")].filter((el) => {
      if ((el as HTMLInputElement).type === "hidden" || el.closest("[hidden],[aria-hidden=true]")) return false;
      const r = el.getBoundingClientRect();
      return r.width > 0 && r.height > 0;
    });
    const covered = (el: HTMLElement) => {
      if (el.closest("[data-help-scope]")) return true;
      // Its own label, or the field around it (up to two levels), holds a "?".
      let node: HTMLElement | null = el;
      for (let i = 0; i < 3 && node; i++, node = node.parentElement) if (node.querySelector("[data-help-topic]")) return true;
      return false;
    };
    return controls.filter((el) => !covered(el)).map((el) => el.getAttribute("aria-label") ?? el.getAttribute("name") ?? el.outerHTML.slice(0, 120));
  });
  expect(uncovered, where).toEqual([]);
}

test("every input on every page has help beside it", async ({ page }) => {
  test.setTimeout(420_000);
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  cli("seed-demo", "--org", ORG, "--count", "60");
  cli("seed-backlog", "--org", ORG, "--count", "300");
  await onboardAdmin(page, `e2e-audit-${Date.now().toString(36)}@example.test`, "Harbor-Quartz-Willow-47");

  const nav = (name: string) => page.getByRole("link", { name, exact: true }).first().click();
  await auditHelp(page, "home");

  await nav("Candidates");
  await expect(page.getByTestId("search-summary")).toContainText("result");
  await auditHelp(page, "candidates");
  await page.getByLabel("Exact phrase in CV text").check();
  await auditHelp(page, "candidates (exact phrase)");
  await page.getByLabel("Exact phrase in CV text").uncheck();

  await page.locator("[data-hit-index='0']").click();
  await expect(page.getByTestId("candidate-name")).toBeVisible();
  await auditHelp(page, "candidate overview");
  await page.getByRole("button", { name: "Edit" }).first().click();
  await auditHelp(page, "candidate edit");
  await page.getByTestId("erase-open").click();
  await auditHelp(page, "candidate erase");
  for (const tab of ["CV", "Applications", "Emails", "Notes", "Activity"]) {
    await page.getByRole("tab", { name: tab }).click();
    await auditHelp(page, `candidate ${tab}`);
  }

  await nav("Jobs");
  await auditHelp(page, "jobs");
  await page.getByRole("link", { name: "New job" }).click();
  await auditHelp(page, "new job");
  await nav("Jobs");
  await page.getByRole("tab", { name: "Open" }).click();
  await page.locator("main table a").first().click();
  await expect(page.getByTestId("job-code")).toBeVisible();
  await page.getByRole("button", { name: "Add criterion" }).click();
  await auditHelp(page, "job details and rubric");
  await page.getByRole("tab", { name: "Applicants" }).click();
  await auditHelp(page, "job applicants");
  await page.getByRole("tab", { name: "Publish" }).click();
  await page.getByTestId("post-create").click();
  await expect(page.getByTestId("post-text").first()).not.toHaveValue("", { timeout: 60_000 });
  await auditHelp(page, "job publish");

  await nav("Unassigned");
  await auditHelp(page, "inbox");

  for (const name of ["Users", "Mail sources", "Pipeline", "Backlog", "AI", "Social", "Storage", "Settings", "Organization", "Companies", "Audit log"]) {
    await nav(name);
    await auditHelp(page, name);
  }
  await nav("Companies");
  await page.getByRole("button", { name: "New company" }).click();
  await auditHelp(page, "company form");
  await nav("Mail sources");
  await page.getByRole("button", { name: "Add a mailbox" }).click();
  await auditHelp(page, "mail source form");
  await page.getByLabel("Mailbox type").selectOption("Gmail");
  await auditHelp(page, "Gmail source form (service account)");
  await page.getByRole("radio", { name: /Google account consent/ }).check();
  await auditHelp(page, "Gmail source form (consent)");
  await page.getByLabel("Mailbox type").selectOption("Imap");
  await auditHelp(page, "IMAP source form");
  await nav("AI");
  await page.getByRole("button", { name: "Add provider" }).click();
  if (screens) await shot(page, page.locator("main form").first(), "ai-form");
  await auditHelp(page, "AI provider form");

  await page.goto("/me");
  await auditHelp(page, "profile");
});
