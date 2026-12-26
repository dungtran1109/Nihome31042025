import { expect, test } from "../fixtures/auth";

test("cancelled Google callback clears the URL and leaves password sign-in available", async ({
  page,
}) => {
  await page.addInitScript(() => localStorage.setItem("nicon_lang", "en"));
  const errors: string[] = [];
  page.on("pageerror", (error) => errors.push(error.message));

  for (const width of [1280, 390]) {
    await page.setViewportSize({ width, height: 844 });
    await page.goto("/login?error=access_denied&state=test-cancelled");
    await expect(page.getByRole("alert")).toContainText("Google sign-in was cancelled");
    await expect(page).toHaveURL(/\/login$/);
    await expect(page.locator("#login-identifier")).toBeEnabled();
    await expect(page.locator("#login-password")).toBeEnabled();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(
      width,
    );
  }
  expect(errors).toEqual([]);
});
