import { expect, test } from '@playwright/test';

test('a service from another EU country: the app calculates the VAT, the supplier gets the net amount', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Relaties' }).click();
  await page.getByTestId('suppliers').getByRole('button', { name: 'Nieuwe leverancier' }).click();
  await page.getByLabel('Naam', { exact: true }).fill('Dublin Software Ltd');
  await page.getByLabel('Landcode').fill('IE');
  await page.getByRole('button', { name: 'Opslaan' }).click();
  await expect(page.getByRole('cell', { name: 'Dublin Software Ltd', exact: true })).toBeVisible();

  await page.getByRole('link', { name: 'Inkoop' }).click();
  await page.getByLabel('Leverancier', { exact: true }).selectOption({ label: 'Dublin Software Ltd' });
  await page.getByLabel('Factuurnummer leverancier').fill('IE-1');
  await page.getByLabel('Omschrijving', { exact: true }).fill('Softwareabonnement');
  await page.getByLabel('Bedrag excl. btw').fill('100,00');
  await page.getByLabel('Btw', { exact: true }).selectOption('NON_EU_SERVICES_21');
  await page.getByRole('button', { name: 'Boeken' }).click();
  await expect(page.getByRole('status')).toContainText('past niet bij het land van deze leverancier (IE)');

  await page.getByLabel('Btw', { exact: true }).selectOption('EU_SERVICES_21');
  await expect(page.getByLabel('Btw volgens bon')).toHaveCount(0);
  await expect(page.getByText('ongeveer € 21,00 btw zelf aan (rubriek 4b)')).toBeVisible();
  await page.getByRole('button', { name: 'Boeken' }).click();
  await expect(page.getByRole('status')).toHaveText('Inkoopfactuur geboekt.');
  await expect(page.getByTestId('bill-outstanding-IE-1')).toHaveText('€ 100,00');
});
