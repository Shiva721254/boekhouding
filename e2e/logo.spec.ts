import { test, expect } from '@playwright/test';
import { join } from 'node:path';

test('owner sets, previews and removes the invoice logo', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();

  const card = page.getByTestId('logo');
  await expect(card).toContainText('Nog geen logo.');
  await card.getByLabel('Logo kiezen').setInputFiles(join(process.cwd(), 'tests', 'fixtures', 'logos', 'logo-cmyk.jpg'));
  await expect(page.getByRole('status')).toContainText('CMYK');
  await card.getByLabel('Logo kiezen').setInputFiles(join(process.cwd(), 'tests', 'fixtures', 'logos', 'logo-rgba.png'));
  await expect(page.getByRole('status')).toContainText('Logo opgeslagen');
  const img = card.getByRole('img', { name: 'Huidig logo' });
  await expect(img).toBeVisible();
  await expect.poll(() => img.evaluate((i: HTMLImageElement) => i.naturalWidth)).toBe(60); // visible comes before loaded

  // That the next invoice PDF carries it is checked in LogoTests (xUnit); issuing one here would use up invoice
  // number 2026-0001 that the slice test expects in this shared demo workspace.

  await card.getByRole('button', { name: 'Logo verwijderen' }).click();
  await expect(card).toContainText('Nog geen logo.');
});
