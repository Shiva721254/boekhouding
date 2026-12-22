import { expect, test } from '@playwright/test';

// Uses a customer of its own, so the shared demo customer keeps its name for the other tests.
test('customer: add, correct the address and e-mail, and refuse a wrong e-mail address', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Relaties' }).click();

  await page.getByRole('button', { name: 'Nieuwe klant' }).click();
  const form = page.getByTestId('relatie-formulier');
  await form.getByLabel('Naam').fill('Bakkerij Tikfout');
  await form.getByLabel('Plaats').fill('Lieden');
  await form.getByRole('button', { name: 'Opslaan' }).click();
  await expect(page.getByRole('status')).toContainText('Bakkerij Tikfout is opgeslagen.');

  await page.getByRole('button', { name: 'Bakkerij Tikfout wijzigen' }).click();
  await expect(form).toContainText('Facturen die al zijn uitgereikt veranderen niet');
  await expect(form.getByLabel('Plaats')).toHaveValue('Lieden');
  await form.getByLabel('Naam').fill('Bakkerij Zonder Fout');
  await form.getByLabel('Plaats').fill('Leiden');
  await form.getByLabel('E-mailadres').fill('bakker@@');
  await form.getByRole('button', { name: 'Opslaan' }).click();
  await expect(form).toBeVisible(); // the browser refuses the address; nothing is saved
  await form.getByLabel('E-mailadres').fill('bakker@voorbeeld.test');
  await page.screenshot({ path: 'test-results/relaties.png', fullPage: true });
  await form.getByRole('button', { name: 'Opslaan' }).click();
  await expect(page.getByRole('status')).toContainText('Bakkerij Zonder Fout is opgeslagen.');
  const row = page.getByTestId('customers').getByRole('row', { name: /Bakkerij Zonder Fout/ });
  await expect(row).toContainText('Leiden');
  await expect(row).toContainText('bakker@voorbeeld.test');
  await expect(page.getByText('Bakkerij Tikfout')).toHaveCount(0);
});
