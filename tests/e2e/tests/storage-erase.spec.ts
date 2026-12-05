import { expect, test } from "@playwright/test";
import { cli, ensureOrg, onboardAdmin, ORG, totp } from "./helpers";

// Phase 11: Admin → Storage (usage and lifecycle policy) and "Erase candidate" (doc 06 §8) on synthetic demo data.
test("an admin reviews storage and erases a candidate with step-up", async ({ page }) => {
  test.setTimeout(240_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  cli("seed-demo", "--org", ORG, "--count", "60"); // once per org; later runs reuse it
  const email = `e2e-erase-${Date.now().toString(36)}@example.test`;
  const password = "Granite-Willow-Harbor-47";
  const secret = await onboardAdmin(page, email, password);

  // Storage: usage per tier and the policy, default "keep everything".
  await page.getByRole("link", { name: "Storage", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Storage", level: 1 })).toBeVisible();
  await expect(page.getByTestId("tier-Clean")).toBeVisible();
  await expect(page.getByTestId("storage-savings")).toContainText("saved by compression");
  await expect(page.getByTestId("lifecycle-mode")).toHaveValue("KeepCompressed");
  await page.getByTestId("lifecycle-mode").selectOption("PurgeFiles");
  await expect(page.getByTestId("purge-warning")).toBeVisible();
  await page.getByTestId("lifecycle-mode").selectOption("KeepCompressed");

  // Erase: open a candidate, type its code, pick a reason, confirm with password and authenticator code.
  await page.getByRole("link", { name: "Candidates", exact: true }).click();
  await page.getByTestId("search-hit").first().click();
  const code = (await page.getByTestId("candidate-code").textContent())!.trim();
  const url = page.url();
  await page.getByTestId("erase-open").click();
  await expect(page.getByTestId("erase-confirm")).toBeDisabled();
  await page.getByTestId("erase-reason").selectOption("CandidateRequest");
  await page.getByTestId("erase-code").fill(code.toLowerCase());
  await page.getByTestId("erase-confirm").click();
  await expect(page.getByRole("heading", { name: "Confirm it's you" })).toBeVisible();
  await page.getByRole("dialog").getByLabel("Password").fill(password);
  await page.getByRole("dialog").getByLabel("Authenticator code").fill(totp(secret));
  await page.getByRole("dialog").getByRole("button", { name: "Confirm" }).click();
  await expect(page).toHaveURL(/\/candidates$/);

  await page.goto(url);
  await expect(page.getByText("This candidate does not exist", { exact: false })).toBeVisible();
  await page.goto("/admin/audit");
  await expect(page.getByText("candidate.erased").first()).toBeVisible();
});
