import { expect, test } from "@playwright/test";
import { ensureOrg, onboardAdmin } from "./helpers";

// Phase 10: the LinkedIn by-hand flow end to end, and a post without the Job ID is blocked.
test("a LinkedIn post is made by hand and a post without the Job ID cannot be published", async ({ page }) => {
  test.setTimeout(240_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  await onboardAdmin(page, `e2e-social-${Date.now().toString(36)}@example.test`, "Lantern-Harbour-Maple-58");

  // Social admin page: LinkedIn is by hand until LinkedIn approves the app (TALENT_RESERVOIR_LINKEDIN_API is off).
  await page.getByRole("link", { name: "Social", exact: true }).click();
  await expect(page.getByTestId("social-linkedin")).toContainText("Manual posting");

  const title = `Payroll officer ${Date.now().toString(36)}`;
  await page.getByRole("link", { name: "Jobs", exact: true }).click();
  await page.getByRole("link", { name: "New job" }).click();
  await page.getByLabel("Title").fill(title);
  await page.getByLabel("Employment type").selectOption("FullTime");
  await page.getByRole("button", { name: "Create job" }).click();
  const jobCode = (await page.getByTestId("job-code").textContent())!;
  await page.getByRole("button", { name: "Open job" }).click();
  await expect(page.getByTestId("job-status")).toHaveText("Open");

  await page.getByRole("tab", { name: "Publish" }).click();
  await page.getByTestId("post-channel").selectOption("linkedin");
  // "Write from job details": the text at once, ending with the apply line; the image is a separate step.
  await page.getByTestId("post-create").click();
  const post = page.getByTestId("job-post").first();
  const text = post.getByTestId("post-text");
  await expect(text).toHaveValue(new RegExp(`with the subject: ${jobCode}`), { timeout: 10_000 });
  await expect(text).toBeEnabled();
  await expect(post.getByTestId("post-image")).toHaveCount(0);
  await post.getByTestId("post-draw").click();
  await expect(post.getByTestId("post-image")).toBeVisible({ timeout: 60_000 });
  // The image can be downloaded and copied for posting by hand.
  await expect(post.getByTestId("post-download")).toHaveAttribute("href", /download=true/);
  const download = page.waitForEvent("download");
  await post.getByTestId("post-download").click();
  expect((await download).suggestedFilename()).toBe(`${jobCode}-linkedin.png`);
  await page.context().grantPermissions(["clipboard-read", "clipboard-write"]);
  await post.getByTestId("post-copy-image").click();
  await expect(post.getByTestId("post-copy-image")).toHaveText(/Copied/);

  // Without the Job ID the post is blocked.
  const original = await text.inputValue();
  await text.fill(original.replaceAll(jobCode, "the job"));
  await expect(post.getByTestId("post-missing-code")).toBeVisible();
  await post.getByTestId("post-save").click();
  await expect(post.getByTestId("post-problem")).toBeVisible();
  await expect(post.getByTestId("post-publish")).toBeDisabled();

  // Put it back and post by hand.
  await text.fill(original);
  await post.getByTestId("post-save").click();
  await expect(post.getByTestId("post-publish")).toBeEnabled();
  await post.getByTestId("post-publish").click();
  await expect(post.getByTestId("post-status")).toHaveText("Waiting to be posted by hand");
  await expect(post.getByTestId("manual-steps")).toBeVisible();
  await expect(post.getByTestId("manual-download")).toHaveAttribute("href", /download=true/);

  // Only a LinkedIn address is accepted.
  await post.getByTestId("manual-url").fill("https://example.com/post/1");
  await post.getByTestId("manual-mark").click();
  await expect(post.getByTestId("post-status")).toHaveText("Waiting to be posted by hand");
  await post.getByTestId("manual-url").fill("https://www.linkedin.com/feed/update/urn:li:share:7000000000000000001/");
  await post.getByTestId("manual-mark").click();
  await expect(post.getByTestId("post-status")).toHaveText("Published");
  await expect(post.getByTestId("post-link")).toHaveAttribute("href", /linkedin\.com\/feed\/update/);
});

// ADR 0025: the post image design, with its live preview drawn by the extractor through the Worker.
test("an admin designs the post image with a live preview and saves it", async ({ page }) => {
  test.setTimeout(180_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  await onboardAdmin(page, `e2e-card-${Date.now().toString(36)}@example.test`, "Copper-Meadow-Lantern-62");
  await page.getByRole("link", { name: "Social", exact: true }).click();

  const designer = page.getByTestId("card-designer");
  const preview = designer.getByTestId("card-preview");
  await expect(preview).toBeVisible({ timeout: 30_000 });
  const naturalSize = () => preview.evaluate((img: HTMLImageElement) => (img.complete ? `${img.naturalWidth}x${img.naturalHeight}` : ""));
  await expect.poll(naturalSize, { timeout: 30_000 }).toBe("1200x630");

  await designer.getByLabel("Bold banner").check();
  await designer.getByTestId("card-size").selectOption("portrait");
  await expect.poll(naturalSize, { timeout: 30_000 }).toBe("1080x1350");

  // Wording per language; Arabic is typed right to left.
  await designer.getByTestId("card-language").selectOption("ar");
  await expect(designer.getByRole("textbox", { name: "Headline", exact: true })).toHaveAttribute("placeholder", "نحن نوظّف الآن!");
  await designer.getByRole("textbox", { name: "Headline", exact: true }).fill("انضم إلينا");
  await designer.getByRole("button", { name: "Remove highlight 3" }).click();
  await expect(designer.getByLabel("Words of highlight 3")).toHaveCount(0);

  await designer.getByTestId("card-save").click();
  await expect(designer).toContainText("Saved.");
  await page.reload();
  await expect(page.getByTestId("card-designer").getByLabel("Bold banner")).toBeChecked();
  await expect(page.getByTestId("card-size")).toHaveValue("portrait");
  await page.getByTestId("card-language").selectOption("ar");
  await expect(page.getByTestId("card-designer").getByRole("textbox", { name: "Headline", exact: true })).toHaveValue("انضم إلينا");
  await expect(page.getByTestId("card-highlights").getByRole("combobox")).toHaveCount(2);

  // Back to the default, so other specs' post images keep their usual size.
  await page.getByTestId("card-designer").getByLabel("Classic").check();
  await page.getByTestId("card-size").selectOption("landscape");
  await page.getByTestId("card-designer").getByRole("button", { name: "Use the built-in highlights" }).click();
  await page.getByTestId("card-designer").getByRole("textbox", { name: "Headline", exact: true }).fill("");
  await page.getByTestId("card-save").click();
  await expect(page.getByTestId("card-designer")).toContainText("Saved.");
});
