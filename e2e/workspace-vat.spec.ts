import { expect, test } from '@playwright/test';

test('VAT overview: whole euros per box and the exact amounts next to them', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Inkoop' }).click();
  // 50.02 x 21% = 10.5042 -> 10.50: deductible, so 11 on the return. A year without other entries.
  await page.getByLabel('Leverancier', { exact: true }).selectOption({ index: 1 });
  await page.getByLabel('Factuurnummer leverancier').fill('BTW-1');
  await page.getByLabel('Factuurdatum').fill('2026-01-15');
  await page.getByLabel('Omschrijving', { exact: true }).fill('Papier');
  await page.getByLabel('Bedrag excl. btw').fill('50,02');
  await page.getByRole('button', { name: 'Boeken' }).click();
  await expect(page.getByRole('status')).toBeVisible();

  await page.getByRole('link', { name: 'Rapporten' }).click();
  await page.getByLabel('Van', { exact: true }).fill('2026-01-01');
  await page.getByLabel('Tot en met (of per datum)').fill('2026-01-31');
  await page.getByRole('tab', { name: 'Btw' }).click();
  const table = page.getByTestId('vat-return');
  await expect(table.locator('tbody')).toHaveText('5b11€ 10,50');
  await expect(table.locator('tfoot')).toContainText('Terug te vragen');
  await expect(page.getByRole('tabpanel')).toContainText('Controle met het grootboek: Sluit aan');

  // Mark January as filed: 1820 is cleared, and a bill in January is refused from then on.
  const filing = page.getByTestId('vat-filing');
  await filing.getByLabel('Ingediend op').fill('2026-02-10');
  await filing.getByRole('button', { name: 'Als ingediend markeren' }).click();
  await expect(filing.getByRole('status')).toContainText('€ 11 terug te krijgen');
  await expect(filing.locator('tbody')).toContainText('01-01-2026 t/m 31-01-2026');
  await expect(page.getByRole('tabpanel')).toContainText('Controle met het grootboek: Sluit aan');
  await page.screenshot({ path: '/tmp/vat.png', fullPage: true });
  await page.getByRole('link', { name: 'Inkoop' }).click();
  await page.getByLabel('Leverancier', { exact: true }).selectOption({ index: 1 });
  await page.getByLabel('Factuurnummer leverancier').fill('BTW-2');
  await page.getByLabel('Factuurdatum').fill('2026-01-20');
  await page.getByLabel('Omschrijving', { exact: true }).fill('Papier');
  await page.getByLabel('Bedrag excl. btw').fill('10,00');
  await page.getByRole('button', { name: 'Boeken' }).click();
  await expect(page.getByText('De btw-aangifte over deze datum is al ingediend')).toBeVisible();
});
