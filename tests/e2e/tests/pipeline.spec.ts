import { expect, test } from "@playwright/test";
import { ensureOrg, onboardAdmin } from "./helpers";

// Phase 4/5: Admin → Pipeline shows the six stages, the failed steps and the attachment states. (Files reach the
// pipeline from a mailbox; integration tests run the full path with the real ClamAV and extractor.)
test("admin sees the pipeline stages, failures and attachment states", async ({ page }) => {
  test.setTimeout(180_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  const email = `e2e-pipe-${Date.now().toString(36)}@example.test`;
  await onboardAdmin(page, email, "Amber-Harbor-Willow-38");

  await page.getByRole("link", { name: "Pipeline" }).click();
  await expect(page.getByRole("heading", { name: "Pipeline", level: 1 })).toBeVisible();
  const stages = page.getByTestId("pipeline-stage");
  await expect(stages).toHaveCount(6);
  for (const name of [
    "List attachments",
    "Download to quarantine",
    "Virus scan",
    "Extract text and safe PDF",
    "Match candidate and application",
    "AI extraction",
  ])
    await expect(stages.filter({ hasText: name })).toHaveCount(1);
  await expect(page.getByText("No failed steps.")).toBeVisible();

  const filter = page.getByLabel("Show");
  await filter.selectOption("Infected");
  await expect(page.getByText("No attachments in this state.")).toBeVisible();
  await expect(page.getByTestId("infected-alerts")).toHaveCount(0);
});
