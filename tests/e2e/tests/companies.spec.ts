import { expect, test } from "@playwright/test";
import { ensureOrg, onboardAdmin } from "./helpers";

/** 2–6 capitals that differ per run, so the spec can run again against the same organization. */
function prefix(): string {
  const n = Date.now();
  return Array.from({ length: 5 }, (_, i) => String.fromCharCode(65 + (Math.floor(n / 26 ** i) % 26))).join("");
}

// ADR 0026: an admin adds a company; its jobs get the company's Job ID prefix and careers email.
test("admin adds a company and creates a job for it with the company's Job ID", async ({ page }) => {
  test.setTimeout(180_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  const email = `e2e-company-${Date.now().toString(36)}@example.test`;
  await onboardAdmin(page, email, "Willow-Granite-Comet-73");
  const code = prefix();
  const name = `Example Trading ${code}`; // generic test data (rule 15)

  await page.getByRole("link", { name: "Companies" }).click();
  await page.getByRole("button", { name: "New company" }).click();
  const form = page.getByTestId("company-form");
  await form.getByLabel("Name", { exact: true }).fill(name);
  await form.getByLabel("Job ID prefix").fill(code.toLowerCase()); // typed in capitals
  await form.getByLabel("Careers email").fill(`jobs-${code.toLowerCase()}@example.test`);
  await form.getByRole("button", { name: "Create company" }).click();
  await expect(page.getByTestId("companies-table").getByRole("row", { name: new RegExp(name) })).toBeVisible();
  // After creating, its logos can be added.
  await expect(form.getByText("Logo for light backgrounds")).toBeVisible();

  // The same prefix again is refused, by field.
  await page.getByRole("button", { name: "New company" }).click();
  const second = page.getByTestId("company-form").first();
  await second.getByLabel("Name", { exact: true }).fill(`${name} 2`);
  await second.getByLabel("Job ID prefix").fill(code);
  await second.getByRole("button", { name: "Create company" }).click();
  await expect(second.getByText("Another company uses this prefix.")).toBeVisible();

  // A job for the company gets its prefix; the job page shows the company's careers email.
  await page.goto("/jobs/new");
  await page.getByLabel("Company").selectOption({ label: `${name} (${code})` });
  await page.getByLabel("Title").fill(`Storekeeper ${code}`);
  await page.getByRole("button", { name: "Create job" }).click();
  await expect(page.getByText(new RegExp(`${code}-\\d{4}-0001-[0-9A-Z]`)).first()).toBeVisible();
  await expect(page.getByText(`jobs-${code.toLowerCase()}@example.test`).first()).toBeVisible();
  await expect(page.getByLabel("Company")).toBeDisabled();

  // The jobs list filters by company.
  await page.goto("/jobs");
  await page.getByLabel("Company").selectOption({ label: name });
  const rows = page.getByTestId("jobs-table").locator("tbody tr");
  await expect(rows).toHaveCount(1);
  await expect(rows.first()).toContainText(name);
});
