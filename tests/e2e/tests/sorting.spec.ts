import { expect, test, type Locator, type Page } from "@playwright/test";
import { cli, ensureOrg, onboardAdmin, ORG } from "./helpers";

// Sorting: the candidates sort has a direction; Jobs, Unassigned and Users sort by a click on a column heading.
test("an admin sorts candidates both ways and sorts the jobs, unassigned and users tables", async ({ page }) => {
  test.setTimeout(300_000);
  await page.waitForTimeout(61_000); // per-IP sign-in rate limit shared with the other specs
  ensureOrg();
  cli("seed-demo", "--org", ORG, "--count", "60"); // once per org; later runs reuse it
  await onboardAdmin(page, `e2e-sort-${Date.now().toString(36)}@example.test`, "Copper-Meadow-Lantern-82");

  // Candidates: relevance has no direction; a field starts descending and the arrow button reverses it.
  await page.getByRole("link", { name: "Candidates", exact: true }).click();
  const direction = page.getByTestId("sort-direction");
  await expect(direction).toBeDisabled();
  await page.locator('select[id$="-sort"]').selectOption("years_experience");
  await expect(page).toHaveURL(/sort=years_experience%3Adesc|sort=years_experience:desc/);
  await expect(direction).toHaveAccessibleName("Sort direction: Descending");
  await direction.click();
  await expect(page).toHaveURL(/sort=years_experience%3Aasc|sort=years_experience:asc/);
  await expect(direction).toHaveAccessibleName("Sort direction: Ascending");

  // Jobs: newest Job ID first; a click on Job ID reverses, a click on Title sorts A→Z then Z→A.
  await page.getByRole("link", { name: "Jobs", exact: true }).click();
  const codes = () => column(page, 0);
  await expect.poll(async () => (await codes()).length).toBeGreaterThan(1);
  const newestFirst = await codes();
  expect(newestFirst).toEqual(sortedCopy(newestFirst).reverse());
  await page.getByTestId("sort-Code").click();
  await expect.poll(codes).toEqual(sortedCopy(newestFirst));
  await page.getByTestId("sort-Title").click();
  await expect(header(page, "sort-Title")).toHaveAttribute("aria-sort", "ascending");
  // The database's text order (its collation) is not re-implemented here: A→Z starts with "a" and Z→A is its reverse.
  await expect.poll(async () => (await column(page, 1))[0]?.[0]?.toLowerCase()).toBe("a");
  const titlesAtoZ = await column(page, 1);
  await page.getByTestId("sort-Title").click();
  await expect(header(page, "sort-Title")).toHaveAttribute("aria-sort", "descending");
  await expect.poll(() => column(page, 1)).toEqual([...titlesAtoZ].reverse());

  // Unassigned: the sort is in the address, so a reload keeps it.
  await page.getByRole("link", { name: "Unassigned", exact: true }).click();
  await page.getByTestId("sort-Received").click();
  await expect(page).toHaveURL(/sort=Received&dir=asc|dir=asc.*sort=Received/);
  await expect(header(page, "sort-Received")).toHaveAttribute("aria-sort", "ascending");
  await page.reload();
  await expect(header(page, "sort-Received")).toHaveAttribute("aria-sort", "ascending");

  // Users: sorted in the browser.
  await page.goto("/admin/users");
  await expect(header(page, "sort-name")).toHaveAttribute("aria-sort", "ascending");
  await page.getByTestId("sort-email").click();
  await expect.poll(() => column(page, 1)).toEqual(sortedCopy(await column(page, 1)));
  await page.getByTestId("sort-email").click();
  await expect.poll(() => column(page, 1)).toEqual(sortedCopy(await column(page, 1)).reverse());
});

const header = (page: Page, testId: string): Locator => page.locator("th").filter({ has: page.getByTestId(testId) });

async function column(page: Page, index: number): Promise<string[]> {
  return (await page.locator(`tbody tr td:nth-child(${index + 1})`).allInnerTexts()).map((s) => s.trim());
}

const collator = new Intl.Collator(undefined, { sensitivity: "base", numeric: true });
const sortedCopy = (values: string[]) => [...values].sort(collator.compare);
