import { expect, test } from "@playwright/test";
import { ensureOrg, onboardAdmin, solidPng } from "./helpers";

// ADR 0007: an admin changes the theme and uploads a logo; the logo is scanned and re-encoded before it shows.
test("admin themes the organization and uploads a logo; users pick light or dark", async ({ page }) => {
  test.setTimeout(240_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  const email = `e2e-brand-${Date.now().toString(36)}@example.test`;
  await onboardAdmin(page, email, "Copper-Meadow-Signal-58");

  // Theme: generic test colours (no organization's real branding in tests, CLAUDE.md rule 15).
  await page.goto("/admin/organization");
  await page.getByRole("textbox", { name: "Primary colour" }).fill("#0b6e4f");
  await page.getByRole("textbox", { name: "Accent colour" }).fill("#f4a259");
  await page.getByLabel("Header").selectOption("brand");
  await page.getByLabel("Heading font").selectOption("jetbrains-mono");
  await expect(page.getByTestId("theme-preview")).toHaveCSS("--color-primary", "#0b6e4f");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("Organization settings saved.")).toBeVisible();
  await expect(page.locator("header").first()).toHaveCSS("background-color", "rgb(11, 110, 79)");
  await expect(page.getByRole("heading", { name: "Organization" })).toHaveCSS("font-family", /JetBrains Mono/);

  // Logo: uploaded, scanned by ClamAV, re-encoded by the extractor, then shown.
  await page.getByLabel("Logo for light backgrounds").setInputFiles({ name: "logo.png", mimeType: "image/png", buffer: solidPng(400, 100, [11, 110, 79]) });
  const slot = page.getByTestId("slot-logo-light");
  await expect(slot.getByRole("img")).toBeVisible({ timeout: 60_000 });
  const src = await slot.getByRole("img").getAttribute("src");
  const image = await page.request.get(src!); // signed in: several orgs exist locally, so anonymous gets 404
  expect(image.headers()["content-type"]).toBe("image/png");
  expect(image.headers()["content-security-policy"]).toBe("default-src 'none'; sandbox");

  // Something that is not an image is refused by the extractor with a reason.
  await page.getByLabel("Icon").setInputFiles({ name: "fake.png", mimeType: "image/png", buffer: Buffer.from("not really a png") });
  await expect(page.getByTestId("slot-icon").getByText(/Not accepted: The file is not a readable PNG, JPEG or WebP image\./)).toBeVisible({ timeout: 60_000 });

  // Each person can choose dark mode for themselves.
  await page.goto("/me");
  await page.getByLabel("Dark", { exact: true }).check();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
  await page.reload();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
});
