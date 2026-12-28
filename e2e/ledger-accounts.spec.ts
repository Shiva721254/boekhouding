import { expect, test } from '@playwright/test';

test('own ledger account: add it, choose it for a purchase, switch it off', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  const card = page.getByTestId('grootboekrekeningen');
  await expect(card.getByRole('row', { name: /1090 Kruisposten/ })).toContainText('vast');

  // The number has to fit the type; the message says which numbers do.
  await card.getByLabel('Rekeningnummer').fill('4450');
  await card.getByLabel('Naam rekening').fill('Marketing');
  await card.getByLabel('Soort rekening').selectOption('revenue');
  await card.getByRole('button', { name: 'Rekening toevoegen' }).click();
  await expect(page.getByRole('status')).toContainText('Een omzetrekening heeft een nummer van 8000 tot en met 8999');

  await card.getByLabel('Soort rekening').selectOption('expense');
  await card.getByRole('button', { name: 'Rekening toevoegen' }).click();
  await expect(page.getByRole('status')).toContainText('Rekening 4450 toegevoegd.');
  const row = card.getByRole('row', { name: /4450 Marketing/ });
  await expect(row).toContainText('kosten');
  await row.getByLabel('RGS-code 4450').fill('WBedVkkRea');
  await row.getByLabel('RGS-code 4450').press('Tab');
  await expect(page.getByText('RGS-code van 4450 opgeslagen.')).toBeVisible();
  await expect(row.getByLabel('RGS-code 4450')).toHaveValue('WBedVkkRea');
  await card.screenshot({ path: 'test-results/grootboekrekeningen.png' });

  const option = page.getByLabel('Kostenrekening').locator('option', { hasText: '4450 Marketing' });
  await page.getByRole('link', { name: 'Inkoop' }).click();
  await expect(option).toHaveCount(1);

  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  await row.getByRole('button', { name: 'Uitzetten' }).click();
  await expect(row).toContainText('uit');
  await expect(row.getByRole('button', { name: 'Aanzetten' })).toBeVisible();
  await page.getByRole('link', { name: 'Inkoop' }).click();
  await expect(page.getByLabel('Kostenrekening').locator('option', { hasText: '4500 ' })).toHaveCount(1);
  await expect(option).toHaveCount(0);
});
