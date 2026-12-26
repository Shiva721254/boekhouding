import { expect, test } from '@playwright/test';

test('invoice: copy an issued invoice into a new draft and edit the draft', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Facturen' }).click();

  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  const custSelect = page.getByLabel('Klant');
  const firstCustomer = await custSelect.locator('option:not([disabled])').first().getAttribute('value');
  await custSelect.selectOption(firstCustomer!);
  await page.getByLabel('Omschrijving').fill('Maandelijks onderhoud maart');
  await page.getByLabel('Aantal').fill('2');
  await page.getByLabel('Prijs per stuk (excl. btw)').fill('100,00');
  await page.getByRole('button', { name: 'Concept opslaan' }).click();

  const detail = page.getByTestId('invoice-detail');
  await expect(detail).toBeVisible();
  await page.getByRole('button', { name: 'Factuur uitreiken' }).click();
  await expect(page.getByRole('status')).toContainText('is uitgereikt en geboekt.');

  await page.getByRole('button', { name: 'Kopiëren naar concept' }).click();
  await expect(page.getByRole('status')).toContainText('Concept gemaakt op basis van factuur');
  await expect(page.getByTestId('invoice-status')).toHaveText('concept');
  await expect(detail).toContainText('Maandelijks onderhoud maart');

  await page.getByRole('button', { name: 'Concept bewerken' }).click();
  const form = page.getByTestId('edit-draft-form');
  await form.getByLabel('Omschrijving').fill('Maandelijks onderhoud april');
  await form.getByRole('button', { name: 'Wijzigingen opslaan' }).click();
  await expect(page.getByRole('status')).toContainText('Concept is opgeslagen.');
  await expect(detail).toContainText('Maandelijks onderhoud april');
});
