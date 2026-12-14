import { expect, test, type Page } from '@playwright/test';

// The A–D slice through the Dutch UI, against a fresh seeded database (scripts/e2e-server.sh).
// Dates follow "today" so the invoice is not overdue; amounts match tests/fixtures/slice.expected.json.

const todayNl = () => new Intl.DateTimeFormat('nl-NL', { timeZone: 'Europe/Amsterdam', day: '2-digit', month: '2-digit', year: 'numeric' }).format(new Date()).replace(/\//g, '-');

async function invoiceDetail(page: Page, id: string) {
  await page.goto(`/#facturen/${id}`);
  await expect(page.getByTestId('invoice-detail')).toBeVisible();
}

test('invoice → partial bank receipt → allocation → reversal, in the Dutch UI', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await expect(page.getByRole('navigation', { name: 'Hoofdmenu' })).toBeVisible();

  // 1. Draft and issue a €1.000 + 21% btw invoice.
  await page.getByRole('link', { name: 'Facturen' }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await page.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
  await page.getByLabel('Omschrijving').fill('Advieswerk maart');
  await page.getByLabel('Aantal').fill('10');
  await page.getByLabel('Prijs per stuk (excl. btw)').fill('100,00');
  await page.getByRole('button', { name: 'Concept opslaan' }).click();
  await expect(page.getByTestId('invoice-status')).toHaveText('concept');
  const id = page.url().split('/').pop()!;
  await page.getByRole('button', { name: 'Factuur uitreiken' }).click();
  const issued = page.getByRole('status').filter({ hasText: 'is uitgereikt en geboekt' });
  await expect(issued).toBeVisible();
  const number = (await issued.textContent())!.match(/Factuur (\S+) is/)![1];
  expect(number).toMatch(/^\d{4}-0001$/);
  await expect(page.getByTestId('invoice-outstanding')).toContainText('1.210,00');
  await expect(page.getByTestId('invoice-status')).toHaveText('openstaand');

  // 2. Import a bank statement with a €484 receipt (plus a bank fee).
  await page.getByRole('link', { name: 'Bank' }).click();
  const csv = ['Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie',
    `${todayNl()};484,00;NL00TEST0987654321;Klant Testbedrijf B.V.;Deelbetaling factuur ${number};REF-E2E-1`,
    `${todayNl()};-12,50;NL00TEST0555555555;Bank Test;Kosten zakelijke rekening;REF-E2E-2`].join('\r\n');
  await page.getByLabel('CSV-bestand').setInputFiles({ name: 'afschrift.csv', mimeType: 'text/csv', buffer: Buffer.from(csv, 'utf8') });
  await page.getByRole('button', { name: '2 regel(s) verwerken' }).click();
  await expect(page.getByRole('status')).toContainText('2 transactie(s) verwerkt');
  const receipt = page.getByRole('row').filter({ hasText: `Deelbetaling factuur ${number}` });
  await expect(receipt).toContainText('niet gekoppeld');

  // 3. Allocate it to the invoice via the suggestion (which explains why it matches).
  await receipt.getByRole('button', { name: 'Koppelen' }).click();
  await expect(page.getByText(`Factuur ${number} – Klant Testbedrijf B.V.`)).toBeVisible();
  await expect(page.getByText('hoog')).toBeVisible();
  await expect(page.getByLabel('Bedrag toewijzen')).toHaveValue('484,00');
  await page.getByRole('button', { name: 'Bevestig koppeling' }).click();
  await expect(page.getByRole('status')).toContainText(`Betaling gekoppeld aan factuur ${number}`);
  await expect(receipt).toContainText('gekoppeld');

  await invoiceDetail(page, id);
  await expect(page.getByTestId('invoice-outstanding')).toContainText('726,00');
  await expect(page.getByTestId('invoice-status')).toHaveText('deels betaald');
  await page.screenshot({ path: 'docs/evidence/1-na-koppeling-726.png', fullPage: true });
  await page.getByRole('link', { name: 'Overzicht' }).click();
  await expect(page.getByTestId('kpi-outstanding')).toContainText('726,00');

  // 4. Reverse the allocation with a reason: back to €1.210, the statement row stays.
  await invoiceDetail(page, id);
  await page.getByRole('button', { name: 'Terugdraaien' }).click();
  await expect(page.getByRole('status')).toContainText('Vul eerst een reden in');
  await page.getByLabel('Reden (voor terugdraaien of creditnota)').fill('Verkeerde factuur gekozen');
  await page.getByRole('button', { name: 'Terugdraaien' }).click();
  await expect(page.getByRole('status')).toContainText('Toewijzing teruggedraaid');
  await expect(page.getByTestId('invoice-outstanding')).toContainText('1.210,00');
  await expect(page.getByTestId('invoice-status')).toHaveText('openstaand');
  await expect(page.getByText('teruggedraaid: Verkeerde factuur gekozen')).toBeVisible();
  await page.screenshot({ path: 'docs/evidence/2-na-terugdraaien-1210.png', fullPage: true });

  await page.getByRole('link', { name: 'Bank' }).click();
  await expect(receipt).toContainText('484,00');
  await expect(receipt).toContainText('niet gekoppeld');
  await page.screenshot({ path: 'docs/evidence/3-bankregel-behouden.png', fullPage: true });

  // 5. The audit trail records every step.
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  for (const action of ['invoice.issued', 'bank_import.committed', 'allocation.created', 'allocation.reversed'])
    await expect(page.getByRole('cell', { name: action, exact: true }).first()).toBeVisible();
});

test('unsupported VAT treatments are visible but cannot be chosen', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('boekhouder@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Facturen' }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await expect(page.locator('#vat0 option', { hasText: 'nog niet beschikbaar' }).first()).toBeDisabled();
  await expect(page.locator('#vat0 option:not([disabled])')).toHaveCount(2);
});

test('kostenplaats: add one, use it on an invoice, see the result per kostenplaats', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();

  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  await page.getByLabel('Code').fill('assist');
  await page.getByLabel('Naam', { exact: true }).fill('Shiva Assist');
  await page.getByRole('button', { name: 'Kostenplaats toevoegen' }).click();
  await expect(page.getByRole('cell', { name: 'ASSIST', exact: true })).toBeVisible();
  if (process.env.E2E_SHOTS) await page.screenshot({ path: `${process.env.E2E_SHOTS}/1-kostenplaatsen.png`, fullPage: true });

  await page.getByRole('link', { name: 'Facturen' }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await page.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
  await page.getByLabel('Omschrijving').fill('Assist-licenties');
  await page.getByLabel('Aantal').fill('3');
  await page.getByLabel('Prijs per stuk (excl. btw)').fill('50,00');
  await page.locator('#cc0').selectOption('ASSIST');
  await page.getByRole('button', { name: 'Concept opslaan' }).click();
  await expect(page.getByTestId('invoice-detail')).toContainText('ASSIST');
  await page.getByRole('button', { name: 'Factuur uitreiken' }).click();
  await expect(page.getByTestId('invoice-status')).toHaveText('openstaand');

  await page.getByRole('link', { name: 'Rapporten' }).click();
  await page.getByRole('tab', { name: 'Per kostenplaats' }).click();
  const row = page.getByRole('row', { name: /ASSIST Shiva Assist/ });
  await expect(row).toContainText('€ 150,00');
  if (process.env.E2E_SHOTS) await page.screenshot({ path: `${process.env.E2E_SHOTS}/2-resultaat-per-kostenplaats.png`, fullPage: true });
});
