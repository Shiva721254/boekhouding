import { expect, test } from '@playwright/test';
import { addPastYear, PAST } from './year';

test('a service to a business in another EU country: no VAT, box 3b and the ICP list', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await addPastYear(page);
  await page.getByRole('link', { name: 'Relaties' }).click();
  await page.getByTestId('customers').getByRole('button', { name: 'Nieuwe klant', exact: true }).click();
  await page.getByLabel('Naam', { exact: true }).fill('Berlin Beratung GmbH');
  await page.getByLabel('Adres', { exact: true }).fill('Teststrasse 1');
  await page.getByLabel('Plaats').fill('Berlin');
  await page.getByLabel('Landcode').fill('DE');
  await page.getByRole('button', { name: 'Opslaan' }).click();
  await expect(page.getByRole('cell', { name: 'Berlin Beratung GmbH', exact: true })).toBeVisible();

  // A month without other sales in the shared test data.
  await page.getByRole('link', { name: 'Facturen' }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await page.getByLabel('Klant', { exact: true }).selectOption({ label: 'Berlin Beratung GmbH' });
  await page.getByLabel('Factuurdatum').fill(`${PAST}-02-20`);
  await page.getByLabel('Leverdatum').fill(`${PAST}-02-20`);
  await page.locator('#desc0').fill('Advies');
  await page.locator('#price0').fill('2000,00');
  await expect(page.getByTestId('reverse-charge-hint')).toHaveCount(0);
  await page.locator('#vat0').selectOption('EU_B2B_SERVICES');
  await expect(page.getByTestId('reverse-charge-hint')).toContainText('VIES');
  await page.getByRole('button', { name: 'Concept opslaan' }).click();
  await page.getByRole('button', { name: /uitreiken/i }).first().click();
  await expect(page.getByText('Het btw-id van de klant ontbreekt')).toBeVisible();

  await page.getByRole('link', { name: 'Relaties' }).click();
  await page.getByRole('button', { name: 'Berlin Beratung GmbH wijzigen' }).click();
  await page.getByLabel('Btw-id').fill('DE123456789');
  await page.getByRole('button', { name: 'Opslaan' }).click();
  await expect(page.getByRole('status')).toBeVisible();
  await page.getByRole('link', { name: 'Facturen' }).click();
  await expect(page.getByRole('heading', { name: 'Facturen', exact: true })).toBeVisible();
  await page.getByRole('row', { name: /Berlin Beratung/ }).getByRole('link').first().click();
  await page.getByRole('button', { name: /uitreiken/i }).first().click();
  await expect(page.getByText(/is uitgereikt/)).toBeVisible();

  await page.getByRole('link', { name: 'Rapporten' }).click();
  await page.getByLabel('Van', { exact: true }).fill(`${PAST}-02-01`);
  await page.getByLabel('Tot en met (of per datum)').fill(`${PAST}-02-28`);
  await page.getByRole('tab', { name: 'Btw' }).click();
  await expect(page.getByTestId('icp').locator('tbody')).toHaveText('DE123456789Berlin Beratung GmbH€ 2.000,00');
  await expect(page.getByTestId('vat-return')).toContainText('3b2000');
});
