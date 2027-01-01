import { expect, test } from '@playwright/test';

test('remove the details of a customer on request', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Relaties' }).click();
  await page.getByRole('button', { name: 'Nieuwe klant', exact: true }).click();
  const form = page.getByTestId('relatie-formulier');
  await form.getByLabel('Naam').fill('Persoon Vergeetmij');
  await form.getByLabel('E-mailadres').fill('vergeetmij@voorbeeld.test');
  await form.getByRole('button', { name: 'Opslaan' }).click();

  await page.getByRole('button', { name: 'Gegevens van Persoon Vergeetmij verwijderen' }).click();
  const ask = page.getByTestId('relatie-verwijderen');
  await expect(ask).toContainText('Dit kan niet ongedaan worden gemaakt');
  await page.screenshot({ path: 'test-results/relatie-verwijderen.png', fullPage: true });
  await ask.getByRole('button', { name: 'Annuleren' }).click();
  await expect(page.getByText('Persoon Vergeetmij')).toBeVisible();

  await page.getByRole('button', { name: 'Gegevens van Persoon Vergeetmij verwijderen' }).click();
  await ask.getByRole('button', { name: 'Definitief verwijderen' }).click();
  await expect(page.getByRole('status')).toHaveText('De gegevens zijn verwijderd.', { timeout: 20_000 });
  await expect(page.getByText('Persoon Vergeetmij')).toHaveCount(0);
  await expect(page.getByText('vergeetmij@voorbeeld.test')).toHaveCount(0);
  await expect(page.getByTestId('customers')).toContainText('Verwijderd (op verzoek)');
});
