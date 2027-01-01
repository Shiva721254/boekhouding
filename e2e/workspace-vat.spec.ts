import { expect, test } from '@playwright/test';
import { addPastYear, PAST } from './year';

test('VAT overview: whole euros per box and the exact amounts next to them', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await addPastYear(page);
  await page.getByRole('link', { name: 'Inkoop' }).click();
  // 50.02 x 21% = 10.5042 -> 10.50: deductible, so 11 on the return. A year without other entries.
  await page.getByLabel('Leverancier', { exact: true }).selectOption({ index: 1 });
  await page.getByLabel('Factuurnummer leverancier').fill('BTW-1');
  await page.getByLabel('Factuurdatum').fill(`${PAST}-01-15`);
  await page.getByLabel('Omschrijving', { exact: true }).fill('Papier');
  await page.getByLabel('Bedrag excl. btw').fill('50,02');
  await page.getByRole('button', { name: 'Boeken' }).click();
  await expect(page.getByRole('status')).toBeVisible();

  await page.getByRole('link', { name: 'Rapporten' }).click();
  await page.getByLabel('Van', { exact: true }).fill(`${PAST}-01-01`);
  await page.getByLabel('Tot en met (of per datum)').fill(`${PAST}-01-31`);
  await page.getByRole('tab', { name: 'Btw' }).click();
  const table = page.getByTestId('vat-return');
  await expect(table.locator('tbody')).toHaveText('5b11€ 10,50');
  await expect(table.locator('tfoot')).toContainText('Terug te vragen');
  await expect(page.getByRole('tabpanel')).toContainText('Controle met het grootboek: Sluit aan');

  // Mark January as filed: 1820 is cleared, and a bill in January is refused from then on.
  const filing = page.getByTestId('vat-filing');
  await filing.getByLabel('Ingediend op').fill(`${PAST}-02-10`);
  await filing.getByRole('button', { name: 'Als ingediend markeren' }).click();
  await expect(filing.getByRole('status')).toContainText('€ 11 terug te krijgen');
  await expect(filing.locator('tbody')).toContainText(`01-01-${PAST} t/m 31-01-${PAST}`);
  await expect(page.getByRole('tabpanel')).toContainText('Controle met het grootboek: Sluit aan');
  await page.getByRole('link', { name: 'Inkoop' }).click();
  await page.getByLabel('Leverancier', { exact: true }).selectOption({ index: 1 });
  await page.getByLabel('Factuurnummer leverancier').fill('BTW-2');
  await page.getByLabel('Factuurdatum').fill(`${PAST}-01-20`);
  await page.getByLabel('Omschrijving', { exact: true }).fill('Papier');
  await page.getByLabel('Bedrag excl. btw').fill('10,00');
  await page.getByRole('button', { name: 'Boeken' }).click();
  await expect(page.getByText('De btw-aangifte over deze datum is al ingediend')).toBeVisible();

  // Booked in February instead, as a correction. Reversing a large late bill needs a suppletie.
  const book = async (reference: string, net: string, askedAgain: boolean) => {
    await page.getByLabel('Factuurnummer leverancier').fill(reference);
    await page.getByLabel('Omschrijving', { exact: true }).fill('Papier');
    await page.getByLabel('Bedrag excl. btw').fill(net);
    if (askedAgain) await page.getByRole('button', { name: 'Boeken' }).click();
    const later = page.getByLabel('Boekdatum van de correctie');
    await expect(later).toBeVisible();
    await later.fill(`${PAST}-02-11`);
    await page.getByRole('button', { name: 'Boeken' }).click();
    await expect(page.getByRole('status')).toHaveText('Inkoopfactuur geboekt.');
  };
  await book('BTW-2', '10,00', false);
  await page.getByRole('link', { name: 'Rapporten' }).click();
  await page.getByRole('tab', { name: 'Btw' }).click();
  const corrections = page.getByTestId('vat-corrections');
  await expect(corrections).toContainText('Correctie: € 2,10 terug te krijgen');
  await expect(corrections).toContainText('Samen niet meer dan € 1.000');

  await page.getByRole('link', { name: 'Inkoop' }).click();
  await page.getByLabel('Leverancier', { exact: true }).selectOption({ index: 1 });
  await page.getByLabel('Factuurdatum').fill(`${PAST}-01-20`);
  await book('BTW-3', '5000,00', true);
  await page.getByRole('link', { name: 'Rapporten' }).click();
  await page.getByRole('tab', { name: 'Btw' }).click();
  // January: 10.50 + 2.10 + 1050.00 = 1062.60 -> 1063, and 11 was claimed.
  await expect(corrections).toContainText('Verschil met wat al is aangegeven: € 1052 terug te krijgen');
  await corrections.getByLabel('Suppletie ingediend op').fill(`${PAST}-02-12`);
  await corrections.getByRole('button', { name: 'Suppletie als ingediend markeren' }).click();
  await expect(corrections.getByRole('status')).toContainText('€ 1052 terug te krijgen');
  await expect(corrections.locator('tbody')).toContainText(`01-01-${PAST} t/m 31-01-${PAST}`);

  // Reversing a bill of the filed month asks for a later date too.
  await page.getByRole('link', { name: 'Inkoop' }).click();
  await page.getByRole('row', { name: /BTW-1/ }).getByRole('button', { name: 'Betalingen' }).click();
  await page.getByLabel('Reden voor terugdraaien').fill('Dubbel ingevoerd');
  await page.getByRole('button', { name: 'Inkoopfactuur terugdraaien' }).click();
  await page.getByLabel('Boekdatum van de correctie').fill(`${PAST}-02-13`);
  await page.getByRole('button', { name: 'Inkoopfactuur terugdraaien' }).click();
  await expect(page.getByTestId('bill-status-BTW-1')).toHaveText('teruggedraaid');
});
