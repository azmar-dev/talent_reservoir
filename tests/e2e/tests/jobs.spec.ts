import { expect, test } from "@playwright/test";
import { ensureOrg, onboardAdmin } from "./helpers";

// Phase 2: create a job, build its rubric, open it, and check that an email subject finds it.
test("recruiting admin creates a job with a rubric, opens it and matches a subject", async ({ page }) => {
  test.setTimeout(180_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  const email = `e2e-jobs-${Date.now().toString(36)}@example.test`;
  await onboardAdmin(page, email, "Harbour-Lantern-Quartz-41");
  const title = `Site accountant ${Date.now().toString(36)}`;

  await page.getByRole("link", { name: "Jobs", exact: true }).click();
  await page.getByRole("link", { name: "New job" }).click();

  // "Write with AI" needs a title first; then it answers within seconds: a draft, or why not (no provider here).
  const ai = page.getByTestId("job-ai");
  await ai.getByRole("button", { name: "Write with AI", exact: true }).click();
  await expect(page.getByText("Enter the job title first")).toBeVisible();
  await ai.getByLabel("in").selectOption("ar");
  await page.getByLabel("Title").fill(title);
  await ai.getByRole("button", { name: "Write with AI", exact: true }).click();
  await expect(ai.getByRole("alert").or(ai.getByText("Draft written by"))).toBeVisible({ timeout: 30_000 });
  await expect(ai.getByRole("button", { name: "Write with AI", exact: true })).toBeEnabled();

  await page.getByLabel("Department").fill("Finance");
  await page.getByLabel("Employment type").selectOption("FullTime");
  await page.getByRole("button", { name: "Create job" }).click();

  // A Job ID with a check character is issued at once, and the apply subject shows it.
  const code = page.getByTestId("job-code");
  await expect(code).toHaveText(/^[A-Z]{2,6}-\d{4}-\d{4,6}-[0-9A-Z]$/);
  const jobCode = (await code.textContent())!;
  await expect(page.getByTestId("apply-subject")).toHaveText(`${jobCode} – ${title}`);
  await expect(page.getByTestId("job-status")).toHaveText("Draft");

  // Rubric: a must-have skill as knockout and years of experience.
  const rubric = page.getByTestId("rubric-editor");
  await rubric.getByRole("button", { name: "Add criterion" }).click();
  const first = page.getByTestId("criterion-0");
  await first.getByLabel("Skill").fill("IFRS");
  await first.getByLabel("Importance").selectOption("must");
  await first.getByLabel("Weight").selectOption("3");
  await first.getByLabel("Knockout").check();
  await rubric.getByRole("button", { name: "Add criterion" }).click();
  const second = page.getByTestId("criterion-1");
  await second.getByLabel("Type").selectOption("years_experience");
  await second.getByLabel("At least (years)").fill("5");

  // A protected attribute is refused with the reason next to the field.
  await rubric.getByRole("button", { name: "Add criterion" }).click();
  const third = page.getByTestId("criterion-2");
  await third.getByLabel("Type").selectOption("custom");
  await third.getByLabel("Requirement").fill("Male candidates only");
  await rubric.getByRole("button", { name: "Save rubric" }).click();
  await expect(third.getByText(/protected personal attributes/)).toBeVisible();
  await third.getByRole("button", { name: "Remove" }).click();
  await rubric.getByRole("button", { name: "Save rubric" }).click();
  await expect(rubric.getByText("Rubric saved (version 2).")).toBeVisible();

  // The rubric survives a reload.
  await page.reload();
  await expect(page.getByTestId("criterion-0").getByLabel("Skill")).toHaveValue("IFRS");
  await expect(page.getByTestId("criterion-0").getByLabel("Knockout")).toBeChecked();
  await expect(page.getByTestId("criterion-1").getByLabel("At least (years)")).toHaveValue("5");
  await expect(page.getByTestId("criterion-2")).toHaveCount(0);

  await page.getByRole("button", { name: "Open job" }).click();
  await expect(page.getByTestId("job-status")).toHaveText("Open");

  // A forwarded email with the code in lower case and no check character still finds the open job.
  const [prefix, year, seq] = jobCode.split("-");
  await page.getByLabel("Email subject").fill(`FW: RE: ${prefix!.toLowerCase()} ${year} ${Number(seq)} application`);
  await page.getByRole("button", { name: "Test", exact: true }).click();
  await expect(page.getByTestId("subject-matches")).toContainText(jobCode);
  await expect(page.getByTestId("subject-matches")).toContainText("Probable match");
  await page.getByLabel("Email subject").fill(`Application for ${jobCode}`);
  await page.getByRole("button", { name: "Test", exact: true }).click();
  await expect(page.getByTestId("subject-matches")).toContainText("Exact match");

  // Listed under Open.
  await page.getByRole("link", { name: "All jobs" }).click();
  await page.getByRole("tab", { name: "Open" }).click();
  await expect(page.getByTestId("jobs-table")).toContainText(title);
});
