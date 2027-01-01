import { expect, test } from '@playwright/test';
import { addPastYear, PAST } from './year';

test('search and filter: invoices, purchase bills and quotes', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await addPastYear(page);
  const count = page.getByTestId('filter-count');
  const rows = page.locator('tbody > tr');

  // Purchase bills: own test data, so the counts do not depend on other tests.
  await page.getByRole('link', { name: 'Inkoop' }).click();
  for (const [ref, text, net, date] of [['ZOEK-1', 'Café bezoek', '1000,00', `${PAST}-02-10`], ['ZOEK-2', 'Zoektest papier', '20,00', `${PAST}-03-10`]]) {
    await page.getByLabel('Leverancier', { exact: true }).selectOption({ label: 'Kantoorartikelen Test' });
    await page.getByLabel('Factuurnummer leverancier').fill(ref);
    await page.getByLabel('Factuurdatum').fill(date);
    await page.getByLabel('Vervaldatum').fill(date);
    await page.getByLabel('Omschrijving', { exact: true }).fill(text);
    await page.getByLabel('Bedrag excl. btw').fill(net);
    await page.getByRole('button', { name: 'Boeken' }).click();
    await expect(page.getByTestId(`bill-status-${ref}`)).toHaveText('vervallen');
  }
  const search = page.getByLabel('Zoeken');
  await expect(count).toHaveCount(0);
  await search.fill('zoek-');
  await expect(count).toContainText('2 van');
  await search.fill('kantoor cafe'); // two words in two columns, without the accent
  await expect(rows).toHaveCount(1);
  await expect(rows).toContainText('ZOEK-1');
  await search.fill('1210,00'); // an amount typed without the thousands dot
  await expect(rows.filter({ hasText: 'ZOEK-1' })).toHaveCount(1);
  await search.fill('zoek-');
  await page.getByLabel('Datum vanaf').fill(`${PAST}-03-10`);
  await page.getByLabel('Datum tot en met').fill(`${PAST}-03-10`);
  await expect(rows).toHaveCount(1);
  await expect(rows).toContainText('ZOEK-2');
  await page.screenshot({ path: '/tmp/search.png', fullPage: true });
  await search.fill('bestaat-niet');
  await expect(rows).toHaveText('Geen inkoopfacturen gevonden met dit filter.');
  await page.getByRole('button', { name: 'Filter wissen' }).click();
  await expect(page.getByTestId('bill-status-ZOEK-1')).toBeVisible();

  // Invoices: the status filter is still there after opening an invoice and going back.
  await page.getByRole('link', { name: 'Facturen', exact: true }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await page.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
  await page.getByLabel('Omschrijving').fill('Zoektest');
  await page.getByLabel('Aantal').fill('1');
  await page.getByLabel('Prijs per stuk (excl. btw)').fill('10,00');
  await page.getByRole('button', { name: 'Concept opslaan' }).click();
  await expect(page.getByTestId('invoice-status')).toHaveText('concept');
  await page.getByRole('link', { name: 'Facturen', exact: true }).click();
  await page.getByLabel('Status').selectOption('concept');
  await expect(rows.first()).toContainText('concept');
  await expect(rows.filter({ hasNotText: 'concept' })).toHaveCount(0);
  await rows.first().getByRole('link').click();
  await expect(page.getByTestId('invoice-detail')).toBeVisible();
  await page.getByRole('link', { name: 'Facturen', exact: true }).click();
  await expect(page.getByLabel('Status')).toHaveValue('concept');

  // Quotes: one draft, found by customer.
  await page.getByRole('link', { name: 'Offertes', exact: true }).click();
  await page.getByRole('button', { name: 'Nieuwe offerte' }).click();
  await page.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
  await page.getByLabel('Omschrijving').fill('Zoektest');
  await page.getByLabel('Prijs per stuk').fill('10,00');
  await page.getByRole('button', { name: 'Offerte opslaan' }).click();
  await expect(page.getByTestId('quote-status')).toHaveText('concept');
  await page.getByRole('link', { name: 'Offertes', exact: true }).click();
  await page.getByLabel('Zoeken').fill('testbedrijf 12,10');
  await expect(rows.first()).toContainText('Klant Testbedrijf B.V.');
  await page.getByLabel('Zoeken').fill('onbekend');
  await expect(rows).toHaveText('Geen offertes gevonden met dit filter.');
});
