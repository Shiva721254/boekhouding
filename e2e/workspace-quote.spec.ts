import { expect, test } from '@playwright/test';

test('quote: make, change, make final, accept, turn into a draft invoice, and delete a draft', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Offertes' }).click();

  const form = page.getByTestId('quote-form');
  async function draft(price: string) {
    await page.getByRole('button', { name: 'Nieuwe offerte' }).click();
    await form.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
    await form.getByLabel('Omschrijving').fill('Website bouwen');
    await form.getByLabel('Prijs per stuk (excl. btw)').fill(price);
    await form.getByRole('button', { name: 'Offerte opslaan' }).click();
    await expect(page.getByTestId('quote-status')).toHaveText('concept');
  }

  await draft('100,00');
  await expect(page.getByTestId('quote-total')).toHaveText('€ 121,00');
  await page.getByRole('button', { name: 'Offerte bewerken' }).click();
  await expect(form.getByLabel('Prijs per stuk (excl. btw)')).toHaveValue('100,00');
  await form.getByLabel('Aantal').fill('1,5');
  await form.getByRole('button', { name: 'Offerte opslaan' }).click();
  await expect(page.getByRole('status')).toContainText('Offerte is opgeslagen.');
  await expect(page.getByTestId('quote-total')).toHaveText('€ 181,50');

  await page.getByRole('button', { name: 'Offerte definitief maken' }).click();
  await expect(page.getByTestId('quote-confirm')).toContainText('kan daarna niet meer worden gewijzigd');
  await page.getByRole('button', { name: 'Ja, definitief maken' }).click();
  await expect(page.getByRole('status')).toContainText(/Offerte O\d{4}-\d{4} is definitief/);
  await expect(page.getByTestId('quote-status')).toHaveText('definitief');
  await expect(page.getByRole('button', { name: 'Offerte bewerken' })).toHaveCount(0);
  const pdf = await page.request.get((await page.getByRole('link', { name: 'PDF bekijken' }).getAttribute('href'))!);
  expect(pdf.headers()['content-type']).toBe('application/pdf');
  await page.screenshot({ path: test.info().outputPath('offerte.png'), fullPage: true });

  await page.getByRole('button', { name: 'Klant heeft geaccepteerd' }).click();
  await expect(page.getByTestId('quote-status')).toHaveText('geaccepteerd');
  await page.getByRole('button', { name: 'Conceptfactuur maken' }).click();
  await expect(page.getByRole('heading', { name: /Factuur \(concept\) – Klant Testbedrijf/ })).toBeVisible();
  await page.getByTestId('from-quote').getByRole('link').click();
  await expect(page.getByTestId('quote-invoice')).toContainText('concept');
  await expect(page.getByRole('button', { name: 'Conceptfactuur maken' })).toHaveCount(0);
  // Leave the demo data as it was: other tests count invoices.
  await page.getByTestId('quote-invoice').getByRole('link').click();
  await page.getByRole('button', { name: 'Concept verwijderen' }).click();
  await page.getByRole('button', { name: 'Definitief verwijderen' }).click();
  await expect(page.getByRole('status')).toContainText('Concept is verwijderd.');

  await page.getByRole('link', { name: 'Offertes' }).click();
  await draft('50,00');
  const hash = new URL(page.url()).hash;
  await page.getByRole('button', { name: 'Offerte verwijderen' }).click();
  await page.getByRole('button', { name: 'Ja, verwijderen' }).click();
  await expect(page.getByRole('status')).toContainText('Offerte is verwijderd.');
  await expect(page.locator(`a[href="${hash}"]`)).toHaveCount(0);
});
