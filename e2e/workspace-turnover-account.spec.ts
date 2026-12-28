import { expect, test } from '@playwright/test';

test('own turnover account: add it, give it to a product, and see the turnover there', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();

  // Without an own turnover account the choice is not shown.
  await page.getByRole('link', { name: 'Producten' }).click();
  await page.getByRole('button', { name: 'Toevoegen', exact: true }).click();
  await expect(page.getByLabel('Btw', { exact: true })).toBeVisible();
  await expect(page.getByLabel('Omzetrekening')).toHaveCount(0);

  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  const card = page.getByTestId('grootboekrekeningen');
  await card.getByLabel('Rekeningnummer').fill('8100');
  await card.getByLabel('Naam rekening').fill('Verkoop hardware');
  await card.getByLabel('Soort rekening').selectOption('revenue');
  await card.getByRole('button', { name: 'Rekening toevoegen' }).click();
  await expect(page.getByRole('status')).toContainText('Rekening 8100 toegevoegd.');

  await page.getByRole('link', { name: 'Producten' }).click();
  await page.getByRole('button', { name: 'Toevoegen', exact: true }).click();
  await page.getByLabel('Naam').fill('Laptop refurbished');
  await page.getByLabel('Prijs per stuk').fill('250,00');
  await page.getByLabel('Omzetrekening').selectOption('8100');
  await page.getByRole('button', { name: 'Opslaan' }).click();
  await expect(page.getByRole('status')).toContainText('Laptop refurbished is opgeslagen.');

  await page.getByRole('link', { name: 'Facturen', exact: true }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await page.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
  await page.getByLabel('Product of dienst kiezen').selectOption({ label: 'Laptop refurbished (€ 250,00)' });
  await expect(page.getByLabel('Omzetrekening')).toHaveValue('8100');
  await page.screenshot({ path: '/tmp/turnover-line.png', fullPage: true });
  await page.getByRole('button', { name: 'Concept opslaan' }).click();
  await expect(page.getByTestId('invoice-detail')).toContainText('21% btw (algemeen tarief)');
  await page.getByRole('button', { name: 'Concept bewerken' }).click();
  await expect(page.getByLabel('Omzetrekening')).toHaveValue('8100');
  await page.getByRole('button', { name: 'Wijzigingen opslaan' }).click();
  await page.getByRole('button', { name: 'Factuur uitreiken' }).click();
  await expect(page.getByRole('status').first()).toContainText('is uitgereikt en geboekt');

  await page.getByRole('link', { name: 'Rapporten' }).click();
  await page.getByRole('tab', { name: 'Winst en verlies' }).click();
  await expect(page.locator('main')).toContainText('8100');

  // Leave nothing behind that other tests would see.
  await page.getByRole('link', { name: 'Producten' }).click();
  await page.getByRole('button', { name: 'Laptop refurbished verwijderen' }).click();
  await page.getByRole('button', { name: 'Definitief verwijderen' }).click();
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  await card.getByRole('row', { name: /8100/ }).getByRole('button', { name: 'Uitzetten' }).click();
  await expect(card.getByRole('row', { name: /8100/ })).toContainText('uit');
});
