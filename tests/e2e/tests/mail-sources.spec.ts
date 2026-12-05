import { expect, test } from "@playwright/test";
import { ensureOrg, onboardAdmin, totp } from "./helpers";

// Phase 3: an admin adds a Microsoft 365 mailbox. Credentials need step-up and are never shown again; the
// source cannot be enabled before a connection test passes. (The test itself is not run here: it would
// contact Microsoft. Integration tests cover it against a fake Graph.)
test("admin adds a mailbox source with step-up and cannot enable it untested", async ({ page }) => {
  test.setTimeout(180_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  const email = `e2e-mail-${Date.now().toString(36)}@example.test`;
  const password = "Copper-Meadow-Lantern-62";
  const secret = await onboardAdmin(page, email, password);
  const name = `Careers ${Date.now().toString(36)}`;
  const clientSecret = `e2e-client-secret-${Date.now().toString(36)}`;

  await page.getByRole("link", { name: "Mail sources" }).click();
  await page.getByRole("button", { name: "Add a mailbox" }).click();
  await page.getByLabel("Name", { exact: true }).fill(name);
  await page.getByLabel("Mailbox address").fill("careers@example.test");
  await page.getByLabel("Directory (tenant) ID").fill("11111111-2222-3333-4444-555555555555");
  await page.getByLabel("Application (client) ID").fill("66666666-7777-8888-9999-000000000000");
  await page.getByRole("radio", { name: "Client secret" }).check();
  await page.getByLabel("Secret value").fill(clientSecret);
  await page.getByRole("button", { name: "Save" }).click();

  // Credentials need a fresh password + authenticator confirmation (next TOTP step: the enrolment code is spent).
  const dialog = page.getByRole("dialog");
  await expect(page.getByRole("heading", { name: "Confirm it's you" })).toBeVisible();
  await dialog.getByLabel("Password").fill(password);
  await dialog.getByLabel("Authenticator code").fill(totp(secret, Date.now() + 30_000));
  await dialog.getByRole("button", { name: "Confirm" }).click();

  const card = page.getByTestId("mail-source").filter({ hasText: name });
  await expect(card).toBeVisible();
  await expect(card.getByText("Disabled")).toBeVisible();
  await expect(card.getByText("Not tested")).toBeVisible();
  await expect(card.getByText(/^Client secret, saved/)).toBeVisible();
  await expect(card.getByRole("button", { name: "Enable", exact: true })).toBeDisabled();
  await expect(page.locator("body")).not.toContainText(clientSecret);

  // Renaming does not touch the credentials, so it needs no step-up and keeps the stored secret.
  await card.getByRole("button", { name: "Edit" }).click();
  await card.getByLabel("Name", { exact: true }).fill(`${name} (renamed)`);
  await card.getByRole("button", { name: "Save" }).click();
  await expect(page.getByTestId("mail-source").filter({ hasText: `${name} (renamed)` })).toBeVisible();
});
