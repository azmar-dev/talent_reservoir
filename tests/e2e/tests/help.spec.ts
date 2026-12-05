import { expect, test } from "@playwright/test";
import { cli, ensureOrg, onboardAdmin, ORG } from "./helpers";
import { mark, shot } from "./help-shots";

// Phase 9b: the "?" beside a field opens the help sidebar at that field; the sidebar is at most half the page wide,
// links to step-by-step guides, and Esc gives focus back. With HELP_SCREENS=1 it also regenerates the screenshots
// the help pages show (web/public/help/screens), on synthetic data only (rule 8).
const screens = !!process.env.HELP_SCREENS;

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
    await shot(page, page.locator("main"), "sources-list");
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
  await form.getByLabel("Mailbox address").fill("careers@example.com"); // the page stays usable beside the help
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
  if (screens) await shot(page, page, "help-sidebar");
  await sidebar.getByRole("button", { name: "Back" }).click();
  await expect(sidebar.getByRole("heading", { name: "Mail sources", level: 2 })).toBeVisible();
  await sidebar.getByRole("button", { name: "Close help" }).click();
  await expect(sidebar).toBeHidden();
  await expect(form.getByRole("button", { name: "Help: App registration" })).toBeFocused();
});
