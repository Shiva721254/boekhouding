import { test, expect } from '@playwright/test';

// The Content-Security-Policy (security review, docs/SECURITY-REVIEW.md) must not break the app: the pages load and the
// browser reports no blocked script, style or image.
test('content security policy: the app works and the browser blocks nothing', async ({ page }) => {
  const violations: string[] = [];
  page.on('console', m => { if (/Content Security Policy/i.test(m.text())) violations.push(m.text()); });
  const res = await page.goto('/');
  expect(res?.headers()['content-security-policy']).toContain("script-src 'self'");
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  const nav = page.getByRole('navigation', { name: 'Hoofdmenu' });
  await expect(nav).toBeVisible();
  for (const name of ['Facturen', 'Inkoop', 'Bank', 'Overzicht', 'Beveiliging', 'Periodes en logboek']) {
    await nav.getByRole('link', { name, exact: true }).click();
    await expect(page.locator('main, #app').first()).toBeVisible();
  }
  expect(violations).toEqual([]);
});
