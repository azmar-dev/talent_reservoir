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

// Phase 12: a Gmail source that signs in with Google consent. Saving stores the OAuth client (secret never shown);
// connecting opens Google's page and asks for the address the browser lands on. The consent itself is not done
// here (it would contact Google); integration tests cover it against a fake Gmail.
test("admin adds a Gmail source and starts connecting the Google account", async ({ page, context }) => {
  test.setTimeout(180_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  const email = `e2e-gmail-${Date.now().toString(36)}@example.test`;
  const password = "Copper-Meadow-Lantern-62";
  const secret = await onboardAdmin(page, email, password);
  const name = `Gmail ${Date.now().toString(36)}`;
  const clientSecret = `GOCSPX-e2e-${Date.now().toString(36)}`;

  await page.getByRole("link", { name: "Mail sources" }).click();
  await page.getByRole("button", { name: "Add a mailbox" }).click();
  await page.getByLabel("Mailbox type").selectOption("Gmail");
  await expect(page.getByLabel("Gmail label")).toHaveValue("INBOX");
  await page.getByLabel("Name", { exact: true }).fill(name);
  await page.getByLabel("Mailbox address").fill("careers@example.test");
  await page.getByRole("radio", { name: /Google account consent/ }).check();
  await page.getByLabel("OAuth client ID").fill("123456789012-abcdefghijklmnopqrstuvwxyz012345.apps.googleusercontent.com");
  await page.getByLabel("OAuth client secret").fill(clientSecret);
  await page.getByRole("button", { name: "Save" }).click();

  const dialog = page.getByRole("dialog");
  await expect(page.getByRole("heading", { name: "Confirm it's you" })).toBeVisible();
  await dialog.getByLabel("Password").fill(password);
  await dialog.getByLabel("Authenticator code").fill(totp(secret, Date.now() + 30_000));
  await dialog.getByRole("button", { name: "Confirm" }).click();

  const card = page.getByTestId("mail-source").filter({ hasText: name });
  await expect(card).toBeVisible();
  await expect(card.getByText(/not connected/)).toBeVisible();
  await expect(page.locator("body")).not.toContainText(clientSecret);

  // Connecting opens Google's consent page (read-only scope) and waits for the pasted address. Google itself is
  // never contacted: the page is answered locally.
  await context.route("https://accounts.google.com/**", (route) => route.fulfill({ status: 200, contentType: "text/html", body: "<p>consent</p>" }));
  const popup = context.waitForEvent("page");
  await card.getByRole("button", { name: "Connect Google account", exact: true }).click();
  const google = await popup;
  await google.waitForURL(/accounts\.google\.com/);
  const url = new URL(google.url());
  expect(url.searchParams.get("scope")).toBe("https://www.googleapis.com/auth/gmail.readonly");
  expect(url.searchParams.get("code_challenge_method")).toBe("S256");
  await google.close();
  const connect = card.getByTestId("google-connect");
  await connect.getByLabel("Address after allowing access").fill("http://127.0.0.1/?state=forged&code=nope");
  await connect.getByRole("button", { name: "Finish connecting" }).click();
  await expect(connect.getByRole("alert")).toContainText(/does not belong to the consent/);
});

// Phase 13: an IMAP source. A provider preset fills the server; the app password needs step-up and is never shown;
// Outlook.com is explained as unsupported. The connection itself is covered against GreenMail in integration tests.
test("admin adds an IMAP source from a provider preset", async ({ page }) => {
  test.setTimeout(180_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  const email = `e2e-imap-${Date.now().toString(36)}@example.test`;
  const password = "Copper-Meadow-Lantern-62";
  const secret = await onboardAdmin(page, email, password);
  const name = `IMAP ${Date.now().toString(36)}`;
  const appPassword = `app-pass-${Date.now().toString(36)}`;

  await page.getByRole("link", { name: "Mail sources" }).click();
  await page.getByRole("button", { name: "Add a mailbox" }).click();
  await page.getByLabel("Mailbox type").selectOption("Imap");
  await expect(page.getByLabel("Folder")).toHaveValue("INBOX");
  await page.getByLabel("Provider").selectOption("outlook");
  await expect(page.getByText(/no longer accepts app passwords/)).toBeVisible();
  await page.getByLabel("Provider").selectOption("yahoo");
  await expect(page.getByLabel("Server")).toHaveValue("imap.mail.yahoo.com");
  await expect(page.getByLabel("Port")).toHaveValue("993");
  await page.getByLabel("Name", { exact: true }).fill(name);
  await page.getByLabel("Mailbox address").fill("careers@example.test");
  await page.getByLabel("App password").fill(appPassword);
  await page.getByRole("button", { name: "Save" }).click();

  const dialog = page.getByRole("dialog");
  await expect(page.getByRole("heading", { name: "Confirm it's you" })).toBeVisible();
  await dialog.getByLabel("Password").fill(password);
  await dialog.getByLabel("Authenticator code").fill(totp(secret, Date.now() + 30_000));
  await dialog.getByRole("button", { name: "Confirm" }).click();

  const card = page.getByTestId("mail-source").filter({ hasText: name });
  await expect(card).toBeVisible();
  await expect(card.getByText("imap.mail.yahoo.com:993 · TLS (993)")).toBeVisible();
  await expect(card.getByText(/^App password, saved/)).toBeVisible();
  await expect(card.getByRole("button", { name: "Enable", exact: true })).toBeDisabled();
  await expect(page.locator("body")).not.toContainText(appPassword);
});
