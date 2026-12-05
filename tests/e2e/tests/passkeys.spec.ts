import { expect, test } from "@playwright/test";
import { ensureOrg, linkFromMail, onboardAdmin, totp } from "./helpers";

// Phase 12 passkeys (ADR 0021) with Chrome's virtual authenticator: add one behind step-up, sign in with it alone,
// use it as the second step after the password, remove it.
test("a user adds a passkey, signs in with it, uses it as the second step and removes it", async ({ page }) => {
  test.setTimeout(330_000);
  await page.waitForTimeout(61_000); // a fresh per-IP sign-in rate-limit window
  ensureOrg();
  const id = Date.now().toString(36);
  const email = `e2e-passkey-${id}@example.test`;
  const password = "Harbour-Quill-Meadow-58";
  const secret = await onboardAdmin(page, email, password);

  const cdp = await page.context().newCDPSession(page);
  await cdp.send("WebAuthn.enable");
  await cdp.send("WebAuthn.addVirtualAuthenticator", {
    options: { protocol: "ctap2", transport: "internal", hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true },
  });

  // Add: confirm it's you first, then the authenticator answers.
  await page.goto("/me");
  await page.getByLabel("Passkey name").fill("E2E laptop");
  await page.getByRole("button", { name: "Add a passkey", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Confirm it's you" })).toBeVisible();
  await page.getByRole("dialog").getByLabel("Password").fill(password);
  await page.getByRole("dialog").getByLabel("Authenticator code").fill(totp(secret));
  await page.getByRole("dialog").getByRole("button", { name: "Confirm" }).click();
  await expect(page.getByText("Passkey added.")).toBeVisible();
  await expect(page.getByTestId("passkeys")).toContainText("E2E laptop");
  await linkFromMail(email, "passkey was added");

  // Passwordless sign-in.
  await page.getByRole("button", { name: "Sign out", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Sign in" })).toBeVisible();
  await page.getByRole("button", { name: "Sign in with a passkey", exact: true }).click();
  await expect(page.getByRole("heading", { name: /^Welcome/ })).toBeVisible();

  // As the second step after the password.
  await page.getByRole("button", { name: "Sign out", exact: true }).click();
  await page.getByLabel("Email").fill(email);
  await page.getByLabel("Password").fill(password);
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Two-factor sign-in" })).toBeVisible();
  await page.getByRole("button", { name: "Use a passkey instead", exact: true }).click();
  await expect(page.getByRole("heading", { name: /^Welcome/ })).toBeVisible();

  // Remove it (behind step-up): it no longer signs in.
  await page.goto("/me");
  await page.getByTestId("passkeys").getByRole("button", { name: "Remove" }).click();
  // A new session (signed in again above), so removing asks to confirm it's you.
  const dialog = page.getByRole("dialog");
  await expect(dialog.getByRole("heading", { name: "Confirm it's you" })).toBeVisible();
  await dialog.getByLabel("Password").fill(password);
  await dialog.getByLabel("Authenticator code").fill(totp(secret, Date.now() + 30_000)); // the next window: the earlier code was used
  await dialog.getByRole("button", { name: "Confirm" }).click();
  await expect(page.getByText("Passkey removed.")).toBeVisible();
  await expect(page.getByTestId("passkeys")).toHaveCount(0);
  await page.getByRole("button", { name: "Sign out", exact: true }).click();
  await page.waitForTimeout(61_000); // this test has used up the per-IP sign-in rate limit (10 a minute)
  await page.getByRole("button", { name: "Sign in with a passkey", exact: true }).click();
  await expect(page.getByText("The passkey could not be used")).toBeVisible();
});
