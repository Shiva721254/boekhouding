import { expect, test } from '@playwright/test';

test('kasstelsel: only from the first day of a quarter, and it can be taken back', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  const card = page.getByTestId('cash-basis');
  await expect(card.getByTestId('vat-basis')).toHaveText('factuurstelsel');
  // A message from another part of the page makes room for the next one: two at once covered each other.
  await page.locator('#cccode').fill('MSG');
  await page.locator('#ccname').fill('Melding');
  await page.getByRole('button', { name: 'Kostenplaats toevoegen' }).click();
  await expect(page.getByRole('status')).toContainText('Kostenplaats MSG toegevoegd');
  await card.getByLabel('Kasstelsel vanaf').fill('2040-04-02');
  await card.getByRole('button', { name: 'Kasstelsel instellen' }).click();
  await expect(page.getByRole('status')).toContainText('eerste dag van een kwartaal');
  await card.getByLabel('Kasstelsel vanaf').fill('2040-04-01');
  await card.getByRole('button', { name: 'Kasstelsel instellen' }).click();
  await expect(page.getByRole('status')).toContainText('Vanaf 01-04-2040 geldt het kasstelsel');
  await expect(card.getByText('Kasstelsel vanaf 01-04-2040')).toBeVisible();
  await expect(card.getByTestId('vat-basis')).toHaveText('factuurstelsel'); // it has not started yet
  await card.screenshot({ path: '/tmp/cash-basis.png' });
  await card.getByRole('button', { name: 'verwijderen' }).click();
  await expect(page.getByRole('status')).toContainText('verwijderd');
});
