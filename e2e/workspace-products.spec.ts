import { expect, test } from '@playwright/test';

test('products: add one, use it on an invoice and a quote, change the price, delete it', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Producten' }).click();
  await page.getByRole('button', { name: 'Toevoegen' }).click();
  await page.getByLabel('Naam').fill('Website onderhoud');
  await page.getByLabel('Prijs per stuk').fill('1.075,00');
  await page.getByLabel('Btw', { exact: true }).selectOption('NL_LOW_9');
  await page.getByRole('button', { name: 'Opslaan' }).click();
  await expect(page.getByRole('status')).toContainText('Website onderhoud is opgeslagen.');
  await expect(page.locator('tbody')).toContainText('€ 1.075,00');
  await page.screenshot({ path: '/tmp/products.png', fullPage: true });

  // Invoice: choosing it fills the line; the total is 1075.00 + 9% = 1171.75.
  await page.getByRole('link', { name: 'Facturen', exact: true }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await page.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
  await page.getByLabel('Product of dienst kiezen').selectOption({ label: 'Website onderhoud (€ 1.075,00)' });
  await expect(page.getByLabel('Omschrijving')).toHaveValue('Website onderhoud');
  await expect(page.getByLabel('Prijs per stuk')).toHaveValue('1075,00');
  await page.screenshot({ path: '/tmp/product-line.png', fullPage: true });
  await page.getByRole('button', { name: 'Concept opslaan' }).click();
  await expect(page.getByTestId('invoice-detail')).toContainText('€ 1.171,75');
  const invoice = page.url();

  // Quote.
  await page.getByRole('link', { name: 'Offertes', exact: true }).click();
  await page.getByRole('button', { name: 'Nieuwe offerte' }).click();
  await page.getByLabel('Product of dienst kiezen').selectOption({ index: 1 });
  await expect(page.getByLabel('Omschrijving')).toHaveValue('Website onderhoud');
  await expect(page.getByLabel('Btw', { exact: true })).toHaveValue('NL_LOW_9');

  // A new price does not touch the draft; its edit form can pick the new one.
  await page.getByRole('link', { name: 'Producten' }).click();
  await page.getByRole('button', { name: 'Website onderhoud wijzigen' }).click();
  await expect(page.getByLabel('Prijs per stuk')).toHaveValue('1075,00');
  await page.getByLabel('Prijs per stuk').fill('80');
  await page.getByRole('button', { name: 'Opslaan' }).click();
  await expect(page.locator('tbody')).toContainText('€ 80,00');
  await page.goto(invoice);
  await expect(page.getByTestId('invoice-detail')).toContainText('€ 1.171,75');
  await page.getByRole('button', { name: 'Concept bewerken' }).click();
  await page.getByLabel('Product of dienst kiezen').selectOption({ index: 1 });
  await page.getByRole('button', { name: 'Wijzigingen opslaan' }).click();
  await expect(page.getByTestId('invoice-detail')).toContainText('€ 87,20');

  await page.getByRole('link', { name: 'Producten' }).click();
  await page.getByRole('button', { name: 'Website onderhoud verwijderen' }).click();
  await page.getByRole('button', { name: 'Definitief verwijderen' }).click();
  await expect(page.locator('tbody')).toContainText('Nog geen producten of diensten.');
  await page.goto(invoice);
  await expect(page.getByTestId('invoice-detail')).toContainText('Website onderhoud');
});
