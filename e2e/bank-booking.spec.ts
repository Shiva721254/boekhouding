import { expect, test } from '@playwright/test';

const todayNl = () => new Intl.DateTimeFormat('nl-NL', { timeZone: 'Europe/Amsterdam', day: '2-digit', month: '2-digit', year: 'numeric' }).format(new Date());

// A bank fee has no invoice. It is booked straight to a cost account, and can be reversed with a reason.
test('a bank fee without an invoice is booked on a cost account and reversed', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Bank', exact: true }).click();

  const csv = ['Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie',
    `${todayNl()};-9,95;NL00TEST0555555555;Bank Test;Pakketkosten december;REF-E2E-DIRECT`].join('\r\n');
  await page.getByLabel('Afschrift (CAMT.053, MT940 of CSV)').setInputFiles({ name: 'kosten.csv', mimeType: 'text/csv', buffer: Buffer.from(csv, 'utf8') });
  await page.getByRole('button', { name: '1 regel(s) verwerken' }).click();
  await expect(page.getByRole('status')).toContainText('1 transactie(s) verwerkt');
  const fee = page.getByTestId('transacties').getByRole('row').filter({ hasText: 'Pakketkosten december' }).first();
  await expect(fee).toContainText('niet gekoppeld');

  await fee.getByRole('button', { name: 'Koppelen' }).click();
  const form = page.getByTestId('direct-boeken');
  await expect(form.getByLabel('Bedrag boeken')).toHaveValue('9,95');
  // Control accounts and revenue are not offered.
  await expect(form.getByLabel('Grootboekrekening').locator('option', { hasText: /^(1300|1600|1810|8000) / })).toHaveCount(0);
  await form.getByLabel('Grootboekrekening').selectOption('4900');
  await page.screenshot({ path: 'test-results/bank-direct-boeken.png', fullPage: true });
  await form.getByRole('button', { name: 'Bankregel boeken' }).click();
  await expect(page.getByRole('status')).toContainText('Bankregel geboekt op 4900.');
  await expect(fee.getByText('gekoppeld', { exact: true })).toBeVisible();

  await fee.getByRole('button', { name: 'Boeking bekijken' }).click();
  const bookings = page.getByTestId('boekingen');
  await expect(bookings).toContainText('4900 Algemene kosten (ALG)');
  await bookings.getByRole('button', { name: 'Terugdraaien' }).click();
  await expect(page.getByRole('status')).toContainText('Vul eerst een reden in');
  await bookings.getByLabel('Reden voor terugdraaien').fill('Verkeerde rekening');
  await bookings.getByRole('button', { name: 'Terugdraaien' }).click();
  await expect(page.getByRole('status')).toContainText('Boeking teruggedraaid.');
  await expect(fee.getByText('niet gekoppeld', { exact: true })).toBeVisible();
  await fee.getByRole('button', { name: 'Koppelen' }).click();
  await expect(page.getByTestId('boekingen')).toContainText('teruggedraaid: Verkeerde rekening');
});
