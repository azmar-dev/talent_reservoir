import { expect, test } from "@playwright/test";
import { adminInviteLink, ensureOrg, linkFromMail, signIn, totp } from "./helpers";

// Phase 1 acceptance (doc 10): invite → set password → enrol TOTP → login → change email (confirm) → logout others.
test("invite, enrolment, sign-in, email change and signing out other sessions", async ({ page, browser }) => {
  test.setTimeout(240_000);
  await page.waitForTimeout(61_000); // a fresh per-IP sign-in rate-limit window, also when runs follow each other
  ensureOrg();
  const id = Date.now().toString(36);
  const email = `e2e-${id}@example.test`;
  const newEmail = `e2e-new-${id}@example.test`;
  const password = "Juniper-Tidal-Lantern-74";

  // 1. Invite → set password.
  await page.goto(adminInviteLink(email));
  await expect(page.getByRole("heading", { name: /Join/ })).toBeVisible();
  await expect(page).not.toHaveURL(/token=/); // the token is removed from the address bar
  await page.getByLabel("Password", { exact: true }).fill(password);
  await page.getByLabel("Confirm password").fill(password);
  await page.getByRole("button", { name: "Create account" }).click();

  // 2. Mandatory TOTP enrolment.
  await expect(page.getByRole("heading", { name: "Set up two-factor sign-in" })).toBeVisible();
  const secret = (await page.getByTestId("totp-secret").textContent())!.trim();
  await page.getByLabel("Authenticator code").fill(totp(secret));
  await page.getByRole("button", { name: "Verify and finish" }).click();
  await expect(page.getByTestId("recovery-codes").locator("li")).toHaveCount(10);
  await page.getByRole("button", { name: "I have saved these codes" }).click();
  await expect(page.getByRole("heading", { name: /^Welcome/ })).toBeVisible();

  // 3. Sign out, then sign in with password + TOTP.
  await page.getByRole("button", { name: "Sign out" }).click();
  await expect(page.getByRole("heading", { name: "Sign in" })).toBeVisible();
  await signIn(page, email, password, secret);

  // 4. Change email: step-up, confirmation link to the new address, notice to the old one.
  await page.goto("/me");
  await page.getByLabel("New email address").fill(newEmail);
  await page.getByRole("button", { name: "Send confirmation" }).click();
  await expect(page.getByRole("heading", { name: "Confirm it's you" })).toBeVisible();
  await page.getByRole("dialog").getByLabel("Password").fill(password);
  await page.getByRole("dialog").getByLabel("Authenticator code").fill(totp(secret));
  await page.getByRole("dialog").getByRole("button", { name: "Confirm" }).click();
  await expect(page.getByText(`Check ${newEmail} for a confirmation link`)).toBeVisible();
  await linkFromMail(email, "is being changed"); // "this wasn't me" notice to the old address
  await page.goto(await linkFromMail(newEmail, "Confirm your new"));
  await page.getByRole("button", { name: "Confirm change" }).click();
  await expect(page.getByText(`Your email address is now ${newEmail}`)).toBeVisible();

  // 5. A second device signs in with the new address; "sign out all other sessions" ends it.
  const other = await browser.newContext();
  const otherPage = await other.newPage();
  await signIn(otherPage, newEmail, password, secret);
  await page.goto("/me");
  await expect(page.getByTestId("sessions").locator("li")).toHaveCount(2);
  await page.getByRole("button", { name: "Sign out all other sessions" }).click();
  await expect(page.getByText("Signed out 1 other sessions.")).toBeVisible();
  await otherPage.goto("/me");
  await expect(otherPage.getByRole("heading", { name: "Sign in" })).toBeVisible();
  await other.close();
});

test("five wrong passwords lock the account", async ({ page }) => {
  test.setTimeout(240_000);
  // Sign-in endpoints allow 10 requests per minute per IP, and every test here comes from the same IP:
  // let the previous test's window pass first.
  await page.waitForTimeout(61_000);
  ensureOrg();
  const email = `e2e-lock-${Date.now().toString(36)}@example.test`;
  const password = "Marble-Orchid-Falcon-39";
  await page.goto(adminInviteLink(email));
  await page.getByLabel("Password", { exact: true }).fill(password);
  await page.getByLabel("Confirm password").fill(password);
  await page.getByRole("button", { name: "Create account" }).click();
  const secret = (await page.getByTestId("totp-secret").textContent())!.trim();
  await page.getByLabel("Authenticator code").fill(totp(secret));
  await page.getByRole("button", { name: "Verify and finish" }).click();
  await page.getByRole("button", { name: "I have saved these codes" }).click();
  await page.getByRole("button", { name: "Sign out" }).click();

  for (let i = 0; i < 5; i++) {
    await page.getByLabel("Email").fill(email);
    await page.getByLabel("Password").fill(`wrong-password-${i}`);
    await page.getByRole("button", { name: "Sign in", exact: true }).click();
    await expect(page.getByRole("alert")).toContainText("Invalid email or password");
  }
  await page.getByLabel("Password").fill(password);
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page.getByRole("alert")).toContainText("Invalid email or password");
  await expect(page.getByRole("heading", { name: "Two-factor sign-in" })).not.toBeVisible();
});
