import { expect, test } from "@playwright/test";
import { cli, ensureOrg, onboardAdmin, ORG } from "./helpers";

// Phase 9: the backlog import screen on a synthetic historical mailbox (rule 8): the estimate before starting,
// start and pause, a subject cluster mapped to a new legacy job, and bulk assignment in the inbox.
test("an admin sees the estimate, starts and pauses the import, maps a cluster and assigns historical CVs in bulk", async ({ page }) => {
  test.setTimeout(300_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  cli("seed-backlog", "--org", ORG, "--count", "300"); // once per org; later runs reuse it
  const email = `e2e-backlog-${Date.now().toString(36)}@example.test`;
  await onboardAdmin(page, email, "Harbor-Willow-Pencil-47");

  await page.getByRole("link", { name: "Backlog", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Backlog import" })).toBeVisible();

  // The estimate is on screen before anything starts.
  const estimate = page.getByTestId("backlog-estimate");
  await expect(estimate).toContainText("Emails with files");
  await expect(estimate).toContainText("AI extraction cost");
  await expect(estimate).toContainText("Time");

  // Start asks for confirmation with the cost; pause holds the backlog again. (A previous run may have left it running.)
  const status = page.getByTestId("backlog-status");
  if ((await status.textContent()) === "Running") await page.getByRole("button", { name: "Pause import" }).click();
  await expect(status).not.toHaveText("Running");
  await page.getByRole("button", { name: /^(Start|Resume) import$/ }).click();
  await expect(page.getByText(/^Start the import\? The estimated AI cost is/)).toBeVisible();
  await page.getByRole("button", { name: "Yes, start" }).click();
  await expect(status).toHaveText("Running");
  await expect(page.getByTestId("backlog-progress")).toContainText(/of \d+ emails done/);
  await page.getByRole("button", { name: "Pause import" }).click();
  await expect(status).toHaveText("Paused");

  // The largest subject group becomes a legacy job; its emails are assigned.
  const cluster = page.getByTestId("backlog-cluster").first();
  await expect(cluster).toBeVisible({ timeout: 30_000 });
  await cluster.getByRole("button", { name: "Create legacy job and map" }).click();
  await expect(page.getByTestId("backlog-mapped")).toContainText(/Mapped “.+”: \d+ applications assigned/);
  await expect(page.getByTestId("backlog-results")).toContainText("With a job");

  // The inbox shows historical CVs; two are assigned in bulk.
  await page.getByRole("link", { name: "Open the historical CVs in the inbox" }).click();
  await expect(page).toHaveURL(/filter=Backlog/);
  const rows = page.getByTestId("inbox-row");
  await expect(rows.first()).toBeVisible();
  await expect(rows.first()).toContainText("Historical");
  await rows.nth(0).getByRole("checkbox").check();
  await rows.nth(1).getByRole("checkbox").check();
  const bulk = page.getByTestId("inbox-bulk");
  await expect(bulk).toContainText("2 selected of");
  const jobPicker = bulk.getByLabel("Job for the selected CVs");
  await jobPicker.selectOption({ index: 1 });
  await bulk.getByRole("button", { name: "Assign selected" }).click();
  await expect(bulk.getByRole("status")).toHaveText("2 assigned, 0 skipped.");
});
