import { expect, test } from '@playwright/test';

// Runs last: it changes how the shared test data handles VAT, and undoes that at the end.
test('KOR: set it up, book without VAT, and end it', async ({ page }) => {
  const year = Number(new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Amsterdam', year: 'numeric' }).format(new Date()));
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  const card = page.getByTestId('kor');
  await expect(card.getByText('Je doet niet mee.')).toBeVisible();
  await card.getByLabel('Ingangsdatum KOR').fill(`${year}-01-01`);
  await card.getByRole('button', { name: 'KOR instellen' }).click();
  await expect(page.getByRole('status')).toContainText(`Je doet mee aan de KOR vanaf 01-01-${year}`);
  await card.screenshot({ path: '/tmp/kor.png' });

  await page.getByRole('link', { name: 'Inkoop' }).click();
  await expect(page.getByLabel('Bedrag inclusief btw')).toBeVisible();
  await expect(page.getByLabel('Btw volgens bon (optioneel)')).toHaveCount(0);

  await page.getByRole('link', { name: 'Facturen' }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await expect(page.locator('#vat0')).toHaveValue('KOR');

  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  await card.getByRole('button', { name: 'verwijderen' }).click();
  await expect(page.getByRole('status')).toContainText('verwijderd');
  await expect(card.getByText('Je doet niet mee.')).toBeVisible();
});
