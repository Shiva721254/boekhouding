import { expect, test } from '@playwright/test';

test('business asset: buy it, book the depreciation, take it back', async ({ page }) => {
  const year = Number(new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Amsterdam', year: 'numeric' }).format(new Date()));
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Inkoop' }).click();
  await page.getByLabel('Of nieuwe leverancier').fill('Computerwinkel Test');
  await page.getByRole('button', { name: 'Toevoegen', exact: true }).click();
  await expect(page.getByLabel('Leverancier', { exact: true })).not.toHaveValue('');
  await page.getByLabel('Factuurnummer leverancier').fill('LAPTOP-1');
  await page.getByLabel('Factuurdatum').fill(`${year}-07-01`);
  await page.getByLabel('Vervaldatum').fill(`${year}-07-31`);
  await page.getByLabel('Omschrijving').fill('Laptop');
  await page.getByLabel('Bedrag excl. btw').fill('1500,00');
  await expect(page.getByText('Kost het € 450 of meer')).toBeVisible();
  await page.getByLabel('Dit is een bedrijfsmiddel waarop ik afschrijf').check();
  await expect(page.getByLabel('Kostenrekening')).toHaveCount(0);
  await page.locator('form.card').screenshot({ path: '/tmp/asset-form.png' });
  await page.getByLabel('Aantal jaren in gebruik').fill('4');
  await page.getByRole('button', { name: 'Boeken', exact: true }).click();
  await expect(page.getByRole('status')).toContainText('hoogstens 20%');
  await page.getByLabel('Aantal jaren in gebruik').fill('5');
  await page.getByRole('button', { name: 'Boeken', exact: true }).click();
  await expect(page.getByRole('status')).toContainText('Inkoopfactuur geboekt');

  // The answer for this year comes late, after the one for 2025: it must not replace it.
  await page.route(`**/assets/allowance?year=${year}*`, async (route) => { await new Promise((done) => setTimeout(done, 1500)); await route.continue(); }, { times: 1 });
  const late = page.waitForResponse((r) => r.url().includes(`allowance?year=${year}`));
  await page.getByRole('link', { name: 'Bedrijfsmiddelen' }).click();
  await expect(page.getByTestId('next-depreciation')).toContainText('150,00');
  // KIA: one laptop of 1.500 is under the lower limit of 2026 and 2027. The app only knows the years it has a table for.
  const kia = page.getByTestId('kia');
  await page.getByLabel('Jaar van de investering').fill('2025');
  await expect(kia).toContainText('kent de KIA-bedragen van 2025 niet');
  await late;
  await page.waitForTimeout(200);
  await expect(kia).toContainText('kent de KIA-bedragen van 2025 niet');
  await page.getByLabel('Jaar van de investering').fill(String(year));
  await expect(kia).toContainText('Laptop');
  await kia.screenshot({ path: '/tmp/kia.png' });
  if (year === 2026 || year === 2027) await expect(page.getByTestId('kia-amount')).toContainText('0,00');
  if (year === 2026) await expect(kia).toContainText('meer dan € 2.900,00');
  if (year === 2027) await expect(kia).toContainText('meer dan € 3.000,00');
  await page.getByRole('button', { name: `Afschrijving ${year} boeken` }).click();
  await expect(page.getByRole('status')).toContainText('150,00');
  const row = page.getByRole('row', { name: /Laptop Computerwinkel/ });
  await expect(row).toContainText('1.350,00');
  await page.getByRole('button', { name: 'Laptop wijzigen' }).click();
  await page.screenshot({ path: '/tmp/assets.png' });
  await page.getByLabel('Reden voor terugdraaien').fill('Test');
  await page.getByRole('button', { name: `Afschrijving ${year} terugdraaien` }).click();
  await expect(page.getByRole('status')).toContainText('teruggedraaid');
  await expect(page.getByText('Er is nu niets af te schrijven.')).toHaveCount(0);
});

test('business asset from earlier books: take it over, see it, take it back', async ({ page }) => {
  const year = Number(new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Amsterdam', year: 'numeric' }).format(new Date()));
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Beginbalans' }).click();
  const before = await page.getByTestId('suspense-balance').textContent();
  await page.getByLabel('Omschrijving bedrijfsmiddel').fill('Camera');
  await page.getByLabel('Datum waarop je begint').fill(`${year}-01-01`);
  await page.getByLabel('Aankoopdatum').fill(`${year - 2}-06-20`);
  await page.getByLabel('In gebruik vanaf').fill(`${year - 2}-07-01`);
  await page.getByLabel('Aanschafprijs').fill('2400,00');
  await page.getByLabel('Al afgeschreven').fill('600,00');
  await page.getByRole('button', { name: 'Bedrijfsmiddel overnemen' }).click();
  await expect(page.getByRole('status')).toContainText('hoogstens 20%');
  await page.getByLabel('Al afgeschreven').fill('720,00');
  await page.getByTestId('opening-asset').screenshot({ path: '/tmp/opening-asset.png' });
  await page.getByRole('button', { name: 'Bedrijfsmiddel overnemen' }).click();
  await expect(page.getByRole('status')).toContainText('boekwaarde van € 1.680,00');

  await page.getByRole('link', { name: 'Bedrijfsmiddelen' }).click();
  await expect(page.getByRole('row', { name: /Camera Uit je vorige administratie/ })).toContainText('1.680,00');
  await page.getByRole('button', { name: 'Camera wijzigen' }).click();
  await page.screenshot({ path: '/tmp/opening-asset-list.png' });
  await page.getByLabel('Reden voor terugdraaien').fill('Test');
  await page.getByRole('button', { name: 'Overname terugdraaien' }).click();
  await expect(page.getByRole('status')).toContainText('Camera is teruggedraaid');
  await page.getByRole('link', { name: 'Beginbalans' }).click();
  await expect(page.getByTestId('suspense-balance')).toHaveText(before!);
});
