import { expect, test, type Page } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { fromBase32, totp } from './totp';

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
  await page.getByRole('link', { name: 'Bank', exact: true }).click();
  const csv = ['Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie',
    `${todayNl()};484,00;NL00TEST0987654321;Klant Testbedrijf B.V.;Deelbetaling factuur ${number};REF-E2E-1`,
    `${todayNl()};-12,50;NL00TEST0555555555;Bank Test;Kosten zakelijke rekening;REF-E2E-2`].join('\r\n');
  await page.getByLabel('Afschrift (CAMT.053, MT940 of CSV)').setInputFiles({ name: 'afschrift.csv', mimeType: 'text/csv', buffer: Buffer.from(csv, 'utf8') });
  await page.getByRole('button', { name: '2 regel(s) verwerken' }).click();
  await expect(page.getByRole('status')).toContainText('2 transactie(s) verwerkt');
  const receipt = page.getByTestId('transacties').getByRole('row').filter({ hasText: `Deelbetaling factuur ${number}` });
  await expect(receipt).toContainText('niet gekoppeld');

  // 3. Allocate it to the invoice via the suggestion (which explains why it matches).
  await receipt.getByRole('button', { name: 'Koppelen' }).click();
  const suggestion = page.locator('td .card').filter({ hasText: `Factuur ${number} – Klant Testbedrijf B.V.` });
  await expect(suggestion).toBeVisible();
  await expect(suggestion.getByText('hoog')).toBeVisible();
  await expect(page.getByLabel('Bedrag toewijzen')).toHaveValue('484,00');
  await page.getByRole('button', { name: 'Bevestig koppeling' }).click();
  await expect(page.getByRole('status')).toContainText(`Betaling gekoppeld aan factuur ${number}`);
  await expect(receipt).toContainText('gekoppeld');

  await invoiceDetail(page, id);
  await expect(page.getByTestId('invoice-outstanding')).toContainText('726,00');
  await expect(page.getByTestId('invoice-status')).toHaveText('deels betaald');
  await page.screenshot({ path: 'docs/evidence/1-na-koppeling-726.png', fullPage: true });
  await page.getByRole('link', { name: 'Overzicht', exact: true }).click();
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

  await page.getByRole('link', { name: 'Bank', exact: true }).click();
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
  await expect(page.locator('#vat0 option:not([disabled])')).toHaveCount(5);
});

test('supplier bill → outgoing bank payment → allocation → reversal', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();

  // 1. Book a supplier bill of € 100 + 21% btw.
  await page.getByRole('link', { name: 'Inkoop' }).click();
  await page.getByLabel('Leverancier', { exact: true }).selectOption({ label: 'Kantoorartikelen Test' });
  await page.getByLabel('Factuurnummer leverancier').fill('KA-2026-17');
  await page.getByLabel('Omschrijving', { exact: true }).fill('Printerpapier');
  // From € 30.000 on, the form points at the 10-year mark for work on a property.
  await page.getByLabel('Bedrag excl. btw').fill('30000,00');
  await expect(page.getByText('Gaat dit over werk aan een pand')).toBeVisible();
  await page.getByLabel('Hoort bij een pand: 10 jaar bewaren').check();
  await page.getByLabel('Bedrag excl. btw').fill('100,00');
  const receipt = Buffer.from('%PDF-1.4 testbon');
  await page.getByLabel('Bon of factuur').setInputFiles({ name: 'bon-ka-17.pdf', mimeType: 'application/pdf', buffer: receipt });
  await expect(page.getByRole('status')).toContainText('Bon opgeslagen');
  await page.getByRole('button', { name: 'Boeken' }).click();
  await expect(page.getByRole('status')).toContainText('Inkoopfactuur geboekt');
  await expect(page.getByTestId('bill-outstanding-KA-2026-17')).toContainText('121,00');
  // The receipt comes back unchanged, and the file field is empty for the next bill.
  await expect(page.getByLabel('Bon of factuur')).toHaveValue('');
  const [download] = await Promise.all([page.waitForEvent('download'), page.getByRole('link', { name: 'Bon van KA-2026-17 downloaden' }).click()]);
  expect(download.suggestedFilename()).toBe('bon-ka-17.pdf');
  expect(readFileSync(await download.path())).toEqual(receipt);
  await expect(page.getByLabel('Hoort bij een pand: 10 jaar bewaren')).not.toBeChecked();
  const bill = page.getByRole('row', { name: /KA-2026-17/ });
  await bill.getByRole('button', { name: 'Betalingen' }).click();
  await expect(page.getByText('Deze inkoopfactuur wordt 10 jaar bewaard.')).toBeVisible();
  await page.screenshot({ path: '/tmp/bill-retention.png', fullPage: true });
  await page.getByRole('button', { name: 'Termijn van de rekening volgen' }).click();
  await expect(page.getByText('Bewaartermijn: volgens de rekening')).toBeVisible();
  await bill.getByRole('button', { name: 'Betalingen' }).click();
  await page.getByRole('link', { name: 'Rapporten' }).click();
  await page.getByRole('tab', { name: 'Crediteuren' }).click();
  await expect(page.getByTestId('payables-bills').getByRole('row').filter({ hasText: 'KA-2026-17' })).toContainText('121,00');
  await expect(page.getByTestId('payables-bills')).toContainText('Sluit aan');

  // 2. Import the outgoing payment and link it via the suggestion.
  await page.getByRole('link', { name: 'Bank', exact: true }).click();
  const csv = ['Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie',
    `${todayNl()};-121,00;NL00TEST0444444444;Kantoorartikelen Test;Betaling factuur KA-2026-17;REF-E2E-3`].join('\r\n');
  await page.getByLabel('Afschrift (CAMT.053, MT940 of CSV)').setInputFiles({ name: 'afschrift-2.csv', mimeType: 'text/csv', buffer: Buffer.from(csv, 'utf8') });
  await page.getByRole('button', { name: '1 regel(s) verwerken' }).click();
  const row = page.getByTestId('transacties').getByRole('row').filter({ hasText: 'Betaling factuur KA-2026-17' });
  await row.getByRole('button', { name: 'Koppelen' }).click();
  await expect(page.getByTestId('transacties').getByText('Inkoopfactuur KA-2026-17 – Kantoorartikelen Test')).toBeVisible();
  await page.getByRole('button', { name: 'Bevestig koppeling' }).click();
  await expect(page.getByRole('status')).toContainText('Betaling gekoppeld aan inkoopfactuur KA-2026-17');

  await page.getByRole('link', { name: 'Inkoop' }).click();
  await expect(page.getByTestId('bill-status-KA-2026-17')).toHaveText('betaald');
  await expect(page.getByTestId('bill-outstanding-KA-2026-17')).toContainText('0,00');

  // 3. Reverse with a reason: open again, the bank row stays.
  await page.getByRole('row').filter({ hasText: 'KA-2026-17' }).getByRole('button', { name: 'Betalingen' }).click();
  await page.getByLabel('Reden voor terugdraaien').fill('Verkeerde inkoopfactuur');
  await page.getByRole('button', { name: 'Terugdraaien', exact: true }).click();
  await expect(page.getByRole('status')).toContainText('Betaling teruggedraaid');
  await expect(page.getByTestId('bill-outstanding-KA-2026-17')).toContainText('121,00');
  await expect(page.getByText('teruggedraaid: Verkeerde inkoopfactuur')).toBeVisible();
  await page.screenshot({ path: 'docs/evidence/4-inkoopbetaling-teruggedraaid.png', fullPage: true });
  await page.getByRole('link', { name: 'Bank', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Bank', exact: true })).toBeVisible();
  await expect(page.getByTestId('transacties').getByRole('row').filter({ hasText: 'Betaling factuur KA-2026-17' })).toContainText('niet gekoppeld');

  // 4. A wrongly booked bill: reverse it, then book the same number again with the right amount.
  await page.getByRole('link', { name: 'Inkoop' }).click();
  const book = async (net: string) => {
    await page.getByLabel('Leverancier', { exact: true }).selectOption({ label: 'Kantoorartikelen Test' });
    await page.getByLabel('Factuurnummer leverancier').fill('KA-FOUT-1');
    await page.getByLabel('Omschrijving', { exact: true }).fill('Pennen');
    await page.getByLabel('Bedrag excl. btw').fill(net);
    await page.getByRole('button', { name: 'Boeken' }).click();
    await expect(page.getByRole('status')).toContainText('Inkoopfactuur geboekt');
  };
  await book('100,00');
  await page.getByRole('row').filter({ hasText: 'KA-FOUT-1' }).getByRole('button', { name: 'Betalingen' }).click();
  await page.getByLabel('Reden voor terugdraaien').fill('Bedrag was 10 euro');
  await page.getByRole('button', { name: 'Inkoopfactuur terugdraaien' }).click();
  await expect(page.getByRole('status')).toContainText('Inkoopfactuur KA-FOUT-1 teruggedraaid');
  await expect(page.getByTestId('bill-status-KA-FOUT-1')).toHaveText('teruggedraaid');
  await expect(page.getByTestId('bill-outstanding-KA-FOUT-1')).toContainText('0,00');
  await expect(page.getByRole('button', { name: 'Inkoopfactuur terugdraaien' })).toHaveCount(0);
  await page.screenshot({ path: '/tmp/reverse.png', fullPage: true });
  await book('10,00');
  await expect(page.getByTestId('bill-outstanding-KA-FOUT-1').filter({ hasText: '12,10' })).toHaveCount(1);
});

test('partial credit note: credit 2 of 10 hours, then the rest', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Facturen' }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await page.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
  await page.getByLabel('Omschrijving').fill('Training');
  await page.getByLabel('Aantal').fill('10');
  await page.getByLabel('Prijs per stuk (excl. btw)').fill('100,00');
  await page.getByRole('button', { name: 'Concept opslaan' }).click();
  await page.getByRole('button', { name: 'Factuur uitreiken' }).click();
  await expect(page.getByTestId('invoice-outstanding')).toContainText('1.210,00');

  // Without a reason nothing happens.
  await page.getByLabel('Aantal crediteren regel 1').fill('2');
  await page.getByRole('button', { name: 'Creditnota voor deze aantallen' }).click();
  await expect(page.getByRole('status')).toContainText('Vul eerst een reden in');

  await page.getByLabel('Reden (voor terugdraaien of creditnota)').fill('2 uur niet geleverd');
  await page.getByRole('button', { name: 'Creditnota voor deze aantallen' }).click();
  await expect(page.getByRole('status')).toContainText(/Creditnota \d{4}-\d{4} gemaakt/);
  await expect(page.getByTestId('invoice-outstanding')).toContainText('968,00');
  await expect(page.getByTestId('invoice-status')).toHaveText('openstaand');
  await expect(page.getByRole('row').filter({ hasText: 'Training' }).last()).toContainText('8');
  await page.screenshot({ path: 'docs/evidence/5-gedeeltelijke-creditnota.png', fullPage: true });

  await page.getByLabel('Reden (voor terugdraaien of creditnota)').fill('Opdracht geannuleerd');
  await page.getByRole('button', { name: 'Alles crediteren' }).click();
  await expect(page.getByTestId('invoice-outstanding')).toContainText('0,00');
  await expect(page.getByTestId('invoice-status')).toHaveText('gecrediteerd');
  await expect(page.getByRole('heading', { name: "Creditnota's" })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Alles crediteren' })).toHaveCount(0);
});

test('refund: credit part of a paid invoice and pay the customer back', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Facturen' }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await page.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
  await page.getByLabel('Omschrijving').fill('Workshop');
  await page.getByLabel('Aantal').fill('10');
  await page.getByLabel('Prijs per stuk (excl. btw)').fill('100,00');
  await page.getByRole('button', { name: 'Concept opslaan' }).click();
  await page.getByRole('button', { name: 'Factuur uitreiken' }).click();
  const number = (await page.getByRole('status').textContent())!.match(/Factuur (\S+) is/)![1];
  const invoiceUrl = page.url();

  // The customer pays in full.
  await page.getByRole('link', { name: 'Bank', exact: true }).click();
  const csv = (rows: string[]) => ['Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie', ...rows].join('\r\n');
  await page.getByLabel('Afschrift (CAMT.053, MT940 of CSV)').setInputFiles({ name: 'in.csv', mimeType: 'text/csv', buffer: Buffer.from(csv([`${todayNl()};1210,00;NL00TEST0987654321;Klant Testbedrijf B.V.;Betaling ${number};REF-E2E-R1`])) });
  await page.getByRole('button', { name: '1 regel(s) verwerken' }).click();
  await page.getByTestId('transacties').getByRole('row').filter({ hasText: `Betaling ${number}` }).getByRole('button', { name: 'Koppelen' }).click();
  // Several open invoices may match 1.210: pick the card of this invoice.
  await page.locator('td .card').filter({ hasText: `Factuur ${number} – ` }).getByRole('button', { name: 'Bevestig koppeling' }).click();
  await expect(page.getByRole('status')).toContainText('Betaling gekoppeld');

  // Credit 2 hours: refused until the refund is confirmed.
  await page.goto(invoiceUrl);
  await expect(page.getByTestId('invoice-status')).toHaveText('betaald');
  await page.getByLabel('Reden (voor terugdraaien of creditnota)').fill('2 uur niet geleverd');
  await page.getByLabel('Aantal crediteren regel 1').fill('2');
  await page.getByRole('button', { name: 'Creditnota voor deze aantallen' }).click();
  await expect(page.getByRole('status')).toContainText('meer betaald');
  await page.getByLabel('De klant heeft al betaald: ik betaal het verschil terug').check();
  await page.getByRole('button', { name: 'Creditnota voor deze aantallen' }).click();
  await expect(page.getByTestId('invoice-status')).toHaveText('te restitueren');
  await expect(page.getByTestId('to-refund')).toContainText('242,00');

  // Pay it back and link the outgoing payment.
  await page.getByRole('link', { name: 'Bank', exact: true }).click();
  await page.getByLabel('Afschrift (CAMT.053, MT940 of CSV)').setInputFiles({ name: 'out.csv', mimeType: 'text/csv', buffer: Buffer.from(csv([`${todayNl()};-242,00;NL00TEST0987654321;Klant Testbedrijf B.V.;Terugbetaling ${number};REF-E2E-R2`])) });
  await page.getByRole('button', { name: '1 regel(s) verwerken' }).click();
  await page.getByTestId('transacties').getByRole('row').filter({ hasText: `Terugbetaling ${number}` }).getByRole('button', { name: 'Koppelen' }).click();
  const card = page.locator('td .card').filter({ hasText: `Terugbetaling factuur ${number} – Klant Testbedrijf B.V.` });
  await expect(card).toBeVisible();
  await card.getByRole('button', { name: 'Bevestig koppeling' }).click();
  await expect(page.getByRole('status')).toContainText(`Terugbetaling gekoppeld aan factuur ${number}`);

  await page.goto(invoiceUrl);
  await expect(page.getByTestId('invoice-outstanding')).toContainText('0,00');
  await expect(page.getByTestId('invoice-status')).toHaveText('betaald');
  await expect(page.getByRole('heading', { name: 'Terugbetalingen' })).toBeVisible();
  await page.screenshot({ path: 'docs/evidence/6-terugbetaling.png', fullPage: true });
});

test('opening balance: open items from the old system, then the opening balance clears 0990', async ({ page }) => {
  const year = new Date().getFullYear();
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Beginbalans' }).click();
  await expect(page.getByRole('heading', { name: 'Beginbalans', exact: true })).toBeVisible();

  // Customer item F-OUD-117 (€605) and supplier item INK-OUD-9931 (€242), both from December of last year.
  await page.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
  await page.getByLabel('Factuurnummer oude pakket').fill('F-OUD-117');
  await page.locator('#oc-date').fill(`${year - 1}-12-15`);
  await page.locator('#oc-due').fill(`${year - 1}-12-29`);
  await page.locator('#oc-amt').fill('605,00');
  await page.getByRole('button', { name: 'Openstaande post boeken' }).first().click();
  await expect(page.getByRole('status')).toContainText(`Openstaande post F-OUD-117 geboekt (beginbalansdatum 01-01-${year})`);
  await expect(page.getByTestId('suspense-balance')).toContainText('605,00');

  await page.getByLabel('Leverancier', { exact: true }).selectOption({ index: 1 });
  await page.getByLabel('Factuurnummer leverancier').fill('INK-OUD-9931');
  await page.locator('#os-date').fill(`${year - 1}-12-20`);
  await page.locator('#os-due').fill(`${year - 1}-12-31`);
  await page.locator('#os-amt').fill('242,00');
  await page.getByRole('button', { name: 'Openstaande post boeken' }).nth(1).click();
  await expect(page.getByRole('status')).toContainText('Openstaande post INK-OUD-9931 geboekt');
  await expect(page.getByTestId('suspense-balance')).toContainText('363,00');
  await expect(page.getByTestId('opening-complete')).toHaveText('nog niet sluitend');

  // Debtors cannot go into the opening balance itself.
  await page.getByLabel('Beginbalansdatum').fill(`${year}-01-01`);
  await page.getByLabel('Rekening regel 1').fill('1300');
  await page.getByLabel('Debet regel 1').fill('1,00');
  await page.getByRole('button', { name: 'Regel toevoegen' }).click();
  await page.getByLabel('Rekening regel 2').fill('0500');
  await page.getByLabel('Credit regel 2').fill('1,00');
  await page.getByRole('button', { name: 'Beginbalans boeken' }).click();
  await expect(page.getByRole('status')).toContainText('per openstaande post');

  // Bank 1.500 D, 0990 363 D, equity 1.863 C: the suspense account closes.
  await page.getByLabel('Rekening regel 1').fill('1000');
  await page.getByLabel('Debet regel 1').fill('1500,00');
  await page.getByLabel('Rekening regel 2').fill('0990');
  await page.getByLabel('Debet regel 2').fill('363,00');
  await page.getByLabel('Credit regel 2').fill('');
  await page.getByRole('button', { name: 'Regel toevoegen' }).click();
  await page.getByLabel('Rekening regel 3').fill('0500');
  await page.getByLabel('Credit regel 3').fill('1863,00');
  await page.getByRole('button', { name: 'Beginbalans boeken' }).click();
  await expect(page.getByRole('status')).toContainText('Beginbalans geboekt');
  await expect(page.getByTestId('suspense-balance')).toContainText('0,00');
  await expect(page.getByTestId('opening-complete')).toHaveText('sluit');

  // The old invoice is paid through the bank like any other.
  await page.getByRole('link', { name: 'Bank', exact: true }).click();
  const csv = ['Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie',
    `${todayNl()};605,00;NL00TEST0987654321;Klant Testbedrijf B.V.;Betaling factuur F-OUD-117;REF-E2E-O1`].join('\r\n');
  await page.getByLabel('Afschrift (CAMT.053, MT940 of CSV)').setInputFiles({ name: 'oud.csv', mimeType: 'text/csv', buffer: Buffer.from(csv, 'utf8') });
  await page.getByRole('button', { name: '1 regel(s) verwerken' }).click();
  const receipt = page.getByTestId('transacties').getByRole('row').filter({ hasText: 'Betaling factuur F-OUD-117' });
  await receipt.getByRole('button', { name: 'Koppelen' }).click();
  const oldCard = page.locator('td .card').filter({ hasText: 'F-OUD-117' });
  await expect(page.locator('td .card').first()).toContainText('F-OUD-117'); // best match first
  await oldCard.getByRole('button', { name: 'Bevestig koppeling' }).click();
  await expect(page.getByRole('status')).toContainText('Betaling gekoppeld aan factuur F-OUD-117');

  await page.getByRole('link', { name: 'Beginbalans' }).click();
  await expect(page.getByTestId('opening-outstanding-F-OUD-117')).toContainText('0,00');
  await expect(page.getByTestId('opening-outstanding-INK-OUD-9931')).toContainText('242,00');
  await page.screenshot({ path: 'docs/evidence/7-beginbalans.png', fullPage: true });
});

test('opening items imported from CSV: errors per line, then all rows booked at once', async ({ page }) => {
  const year = new Date().getFullYear();
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Beginbalans' }).click();

  // A new customer and the seeded supplier, €150 each: 0990 stays closed for the tests after this one.
  const csv = ['Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag',
    `debiteur;Nieuwe Klant E2E B.V.;F-OUD-200;10-12-${year - 1};;150,00`,
    `crediteur;Kantoorartikelen Test;INK-OUD-300;11-12-${year - 1};10-01-${year};150,00`].join('\r\n');
  await page.getByLabel('Bestand met openstaande posten (CSV)').setInputFiles({ name: 'openstaand.csv', mimeType: 'text/csv', buffer: Buffer.from(csv, 'utf8') });
  await expect(page.getByTestId('import-errors')).toContainText('Regel 2: Klant "Nieuwe Klant E2E B.V." bestaat niet');
  await expect(page.getByTestId('import-commit')).toBeDisabled();

  await page.getByLabel('Ontbrekende relaties aanmaken').check();
  await expect(page.getByTestId('import-errors')).toBeHidden();
  await expect(page.getByTestId('import-summary')).toContainText(`Beginbalansdatum 01-01-${year}`);
  await expect(page.getByRole('row').filter({ hasText: 'F-OUD-200' })).toContainText(`09-01-${year} (termijn)`);
  await page.screenshot({ path: 'docs/evidence/12-import-openstaande-posten.png', fullPage: true });
  await page.getByTestId('import-commit').click();
  await expect(page.getByRole('status')).toContainText('2 openstaande posten geboekt, 1 nieuwe relatie(s) aangemaakt');
  await expect(page.getByTestId('opening-outstanding-F-OUD-200')).toContainText('150,00');
  await expect(page.getByTestId('opening-outstanding-INK-OUD-300')).toContainText('150,00');
  await expect(page.getByTestId('opening-complete')).toHaveText('sluit');
});

test('deadline warning (R-INV-3): a draft past the 15th of the month after supply is flagged, and issuing it warns', async ({ page }) => {
  // Supply on the 1st of two months ago: the deadline (15th of last month) has always passed.
  const now = new Date(new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Amsterdam' }).format(new Date()));
  const supply = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth() - 2, 1));
  const deadline = new Date(Date.UTC(supply.getUTCFullYear(), supply.getUTCMonth() + 1, 15));
  const iso = (d: Date) => d.toISOString().slice(0, 10);
  const nl = (d: Date) => iso(d).split('-').reverse().join('-');

  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Facturen' }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await page.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
  await page.getByLabel('Factuurdatum').fill(iso(now)); // in January the supply falls in a year this workspace does not have
  await page.getByLabel('Leverdatum').fill(iso(supply));
  await page.getByLabel('Omschrijving').fill('Vergeten te factureren');
  await page.getByLabel('Aantal').fill('1');
  await page.getByLabel('Prijs per stuk (excl. btw)').fill('100,00');
  await page.getByRole('button', { name: 'Concept opslaan' }).click();
  await expect(page.getByTestId('invoice-status')).toHaveText('concept');
  const id = page.url().split('/').pop()!;

  const warning = page.getByTestId('deadline-warning');
  await expect(warning).toContainText(`uiterlijk ${nl(deadline)} verstuurd moeten zijn`);
  await expect(warning).toContainText('te laat');

  await page.goto('/#facturen');
  await expect(page.getByTestId(`deadline-badge-${id}`)).toHaveText('termijn verstreken');

  // A late invoice is still issued (the obligation remains), with a warning.
  await page.goto(`/#facturen/${id}`);
  await page.getByRole('button', { name: 'Factuur uitreiken' }).click();
  const issued = page.getByRole('status').filter({ hasText: 'is uitgereikt en geboekt' });
  await expect(issued).toContainText(`had uiterlijk ${nl(deadline)} verstuurd moeten zijn`);
  await expect(page.getByTestId('deadline-warning')).toContainText(`na de termijn van ${nl(deadline)} uitgereikt`);
  await page.screenshot({ path: 'docs/evidence/8-factuurtermijn.png', fullPage: true });
});

test('year-end close: last year is closed, locked and reopened; the current year is blocked', async ({ page }) => {
  const year = Number(new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Amsterdam', year: 'numeric' }).format(new Date()));
  const prev = year - 1;
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  const card = page.getByTestId('year-end');
  await expect(card.getByRole('heading', { name: 'Jaarafsluiting' })).toBeVisible();

  // The current year is still running.
  await card.getByLabel('Boekjaar', { exact: true }).selectOption(String(year));
  await expect(card.getByTestId('year-blocker-YEAR_NOT_ENDED')).toContainText(`loopt nog tot en met 31-12-${year}`);
  await expect(card.getByRole('button', { name: `Boekjaar ${year} afsluiten` })).toBeDisabled();

  // Add last year (no bookings in it) and close it.
  await card.getByLabel('Nieuw boekjaar').fill(String(prev));
  await card.getByRole('button', { name: 'Boekjaar toevoegen' }).click();
  await expect(page.getByRole('status')).toContainText(`Boekjaar ${prev} is aangemaakt`);
  await expect(card.getByLabel('Boekjaar', { exact: true })).toHaveValue(String(prev));
  await expect(card.getByTestId('year-result')).toContainText('0,00');
  await card.getByRole('button', { name: `Boekjaar ${prev} afsluiten` }).click();
  await expect(page.getByRole('status')).toContainText(`Boekjaar ${prev} is afgesloten`);
  await expect(card.getByTestId('year-status')).toHaveText('afgesloten');
  await expect(page.getByRole('row').filter({ hasText: `01-12-${prev} t/m 31-12-${prev}` })).toContainText('afgesloten');

  // Only the owner reopens, with a reason.
  await card.getByLabel('Reden voor heropenen').fill('Correctie test');
  await card.getByRole('button', { name: 'Boekjaar heropenen' }).click();
  await expect(page.getByRole('status')).toContainText(`Boekjaar ${prev} is heropend`);
  await expect(card.getByTestId('year-status')).toHaveText('open');
  await card.screenshot({ path: 'docs/evidence/9-jaarafsluiting.png' });
});


test('two-step login (MFA): enable, log in with a code and with a recovery code, then disable', async ({ page }) => {
  const login = async () => {
    await page.getByLabel('E-mailadres').fill('boekhouder@voorbeeld.test');
    await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
    await page.getByRole('button', { name: 'Inloggen' }).click();
  };
  await page.goto('/');
  await login();
  await page.getByRole('link', { name: 'Beveiliging' }).click();
  await expect(page.getByTestId('mfa-status')).toHaveText('uit');
  await page.getByRole('button', { name: 'Instellen' }).click();
  const secret = fromBase32((await page.getByTestId('mfa-secret').textContent())!);
  await page.getByLabel('Code uit de app').fill(totp(secret));
  await page.getByRole('button', { name: 'Inschakelen' }).click();
  await expect(page.getByRole('status')).toContainText('Inloggen in twee stappen staat aan');
  await expect(page.getByTestId('mfa-status')).toHaveText('aan');
  const codes = await page.getByTestId('recovery-codes').locator('code').allTextContents();
  expect(codes).toHaveLength(10);
  // Evidence screenshot with the codes masked: secrets do not belong in the repository, even synthetic ones.
  await page.locator('main').screenshot({ path: 'docs/evidence/10-tweestaps-inloggen.png', mask: [page.getByTestId('recovery-codes').locator('ul')] });

  // Password alone is not enough; a wrong code counts down the attempts.
  await page.getByRole('button', { name: 'Uitloggen' }).click();
  await login();
  await expect(page.getByRole('heading', { name: 'Inloggen: stap 2' })).toBeVisible();
  await page.getByLabel('Code uit je authenticator-app').fill('000000');
  await page.getByRole('button', { name: 'Bevestigen' }).click();
  await expect(page.getByRole('alert')).toContainText('nog 4 poging(en)');
  await page.getByLabel('Code uit je authenticator-app').fill(totp(secret, 1)); // the enable code's step is used up
  await page.getByRole('button', { name: 'Bevestigen' }).click();
  await expect(page.getByRole('navigation', { name: 'Hoofdmenu' })).toBeVisible();

  // A recovery code works too.
  await page.getByRole('button', { name: 'Uitloggen' }).click();
  await login();
  await page.getByRole('button', { name: 'Herstelcode gebruiken' }).click();
  await page.getByLabel('Herstelcode').fill(codes[0]);
  await page.getByRole('button', { name: 'Bevestigen' }).click();
  await expect(page.getByRole('navigation', { name: 'Hoofdmenu' })).toBeVisible();

  // Turn it off again: password plus a second factor.
  await page.getByRole('link', { name: 'Beveiliging' }).click();
  await expect(page.getByText('nog 9 herstelcode(s) over')).toBeVisible();
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByLabel('Of een herstelcode').fill(codes[1]);
  await page.getByRole('button', { name: 'Uitschakelen' }).click();
  await expect(page.getByRole('status')).toContainText('staat uit');
  await expect(page.getByTestId('mfa-status')).toHaveText('uit');
});

test('login rate limiting: after 10 wrong passwords the address is locked for 15 minutes', async ({ page }) => {
  await page.goto('/');
  // An address that does not exist behaves exactly like a real one.
  for (let i = 0; i < 10; i++) {
    await page.getByLabel('E-mailadres').fill('raden@voorbeeld.test');
    await page.getByLabel('Wachtwoord').fill(`fout-wachtwoord-${i}`);
    await page.getByRole('button', { name: 'Inloggen' }).click();
    await expect(page.getByRole('alert')).toHaveText('E-mailadres of wachtwoord is onjuist.');
  }
  await page.getByLabel('Wachtwoord').fill('nog-een-poging');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await expect(page.getByRole('alert')).toHaveText('Te veel mislukte pogingen. Probeer het over 15 minuten opnieuw.');
});

test('bank import: a file picked before the bank account list has loaded still gets a preview', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await expect(page.getByRole('link', { name: 'Bank', exact: true })).toBeVisible();
  // Slow down the bank account list so the file is picked while it is still loading.
  await page.route('**/bank-accounts', async (route) => { await new Promise((r) => setTimeout(r, 1500)); await route.continue(); });
  await page.getByRole('link', { name: 'Bank', exact: true }).click();
  const csv = ['Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie', `${todayNl()};-1,00;NL00TEST0555555555;Bank Test;Race-test;REF-E2E-RACE`].join('\r\n');
  await page.getByLabel('Afschrift (CAMT.053, MT940 of CSV)').setInputFiles({ name: 'race.csv', mimeType: 'text/csv', buffer: Buffer.from(csv) });
  await expect(page.getByRole('button', { name: '1 regel(s) verwerken' })).toBeVisible();
  await expect(page.getByRole('alert')).toHaveCount(0);
});

test('retention: the owner sees the 7/10-year overview, sets and lifts a legal hold, and marks a real-estate account', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  const card = page.getByTestId('retention');
  await expect(card.getByRole('heading', { name: 'Bewaartermijn' })).toBeVisible();
  await expect(card).toContainText('7 jaar bewaard, gegevens over onroerende zaken 10 jaar');
  await expect(page.getByTestId('retention-hold')).toHaveText('automatisch verwijderen actief');

  // A hold needs a reason.
  await card.getByLabel(/Reden voor bewaarstop/).fill('ja');
  await card.getByRole('button', { name: 'Bewaarstop instellen' }).click();
  await expect(page.getByRole('status')).toContainText('minstens 5 tekens');
  await card.getByLabel(/Reden voor bewaarstop/).fill('boekenonderzoek Belastingdienst');
  await card.getByRole('button', { name: 'Bewaarstop instellen' }).click();
  await expect(page.getByRole('status')).toContainText('Bewaarstop staat aan');
  await expect(page.getByTestId('retention-hold')).toHaveText('bewaarstop actief');
  await expect(card).toContainText('Reden: boekenonderzoek Belastingdienst');

  // 4100 (rent) starts at 7 years; the owner can change it.
  await card.getByText('Rekeningen met gegevens over onroerende zaken (10 jaar)').click();
  await expect(card.getByLabel('4100 Huisvestingskosten')).not.toBeChecked();
  await card.screenshot({ path: 'docs/evidence/11-bewaartermijn.png' });
  await card.getByLabel('4100 Huisvestingskosten').check();
  await expect(page.getByRole('status')).toContainText('4100 Huisvestingskosten: bewaartermijn 10 jaar.');
  await card.getByLabel('4100 Huisvestingskosten').uncheck();
  await expect(page.getByRole('status')).toContainText('bewaartermijn 7 jaar');

  await card.getByRole('button', { name: 'Bewaarstop opheffen' }).click();
  await expect(page.getByTestId('retention-hold')).toHaveText('automatisch verwijderen actief');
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

// Bank match suggestions: after an import the Bank page proposes the open invoice for each line,
// explains why, and books nothing until the user ticks the proposal and confirms it.

test('a receipt quoting the invoice number is proposed, explained and booked only after confirming', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await expect(page.getByRole('navigation', { name: 'Hoofdmenu' })).toBeVisible();

  // An invoice of €500 + 21% btw = €605.
  await page.getByRole('link', { name: 'Facturen' }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await page.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
  await page.getByLabel('Omschrijving').fill('Onderhoud december');
  await page.getByLabel('Aantal').fill('1');
  await page.getByLabel('Prijs per stuk (excl. btw)').fill('500,00');
  await page.getByRole('button', { name: 'Concept opslaan' }).click();
  await page.getByRole('button', { name: 'Factuur uitreiken' }).click();
  const issued = page.getByRole('status').filter({ hasText: 'is uitgereikt en geboekt' });
  await expect(issued).toBeVisible();
  const number = (await issued.textContent())!.match(/Factuur (\S+) is/)![1];
  const invoiceUrl = page.url();

  // The customer pays €605 and quotes the number without dashes.
  await page.getByRole('link', { name: 'Bank', exact: true }).click();
  const csv = ['Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie',
    `${todayNl()};605,00;NL00TEST0987654321;KLANT TESTBEDRIJF BV;Factuur ${number.replace(/-/g, '')};REF-E2E-SUG-1`].join('\r\n');
  await page.getByLabel('Afschrift (CAMT.053, MT940 of CSV)').setInputFiles({ name: 'voorstel.csv', mimeType: 'text/csv', buffer: Buffer.from(csv, 'utf8') });
  await page.getByRole('button', { name: '1 regel(s) verwerken' }).click();
  await expect(page.getByRole('status')).toContainText('1 transactie(s) verwerkt');

  const proposals = page.getByTestId('voorstellen');
  const row = proposals.getByRole('row').filter({ hasText: `Factuur ${number.replace(/-/g, '')}` });
  await expect(row).toContainText(`Factuur ${number} – Klant Testbedrijf B.V.`);
  await expect(row).toContainText('hoog');
  await row.getByText('Waarom?').click();
  await expect(row).toContainText(`Factuurnummer ${number} staat in de omschrijving`);
  await expect(row).toContainText('Bedrag is gelijk aan het openstaande bedrag');
  await page.screenshot({ path: 'test-results/bank-voorstellen.png', fullPage: true });

  // Nothing is booked yet.
  const transaction = page.getByTestId('transacties').getByRole('row').filter({ hasText: `Factuur ${number.replace(/-/g, '')}` }).filter({ has: page.getByRole('button', { name: 'Koppelen' }) });
  await expect(transaction).toContainText('niet gekoppeld');

  await page.getByLabel(`Voorstel ${number} kiezen`).check();
  await page.getByRole('button', { name: '1 geselecteerde koppeling(en) bevestigen' }).click();
  await expect(page.getByRole('status')).toContainText('1 koppeling(en) bevestigd.');
  await expect(page.getByTestId('transacties').getByRole('row').filter({ hasText: `Factuur ${number.replace(/-/g, '')}` }).first()).toContainText('gekoppeld');

  await page.goto(invoiceUrl);
  await expect(page.getByTestId('invoice-status')).toHaveText('betaald');
});
