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
  await page.getByTestId("post-create").click();

  const post = page.getByTestId("job-post").first();
  const text = post.getByTestId("post-text");
  await expect(text).toHaveValue(new RegExp(jobCode), { timeout: 60_000 });
  await expect(post.getByTestId("post-image")).toBeVisible({ timeout: 60_000 });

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
