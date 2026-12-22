import { expect, test } from '@playwright/test';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';

const mailDir = join(process.cwd(), 'test-results', 'mail-5199');
const mailTo = (address: string) => readdirSync(mailDir).filter((f) => f.endsWith('.eml')).map((f) => readFileSync(join(mailDir, f), 'utf8')).filter((t) => t.includes(`To: ${address}`));

// Runs after slice.spec.ts (file order), which expects the first invoice number of the year.
// Uses a customer of its own and credits the invoice at the end, so the amounts the other tests check do not change.
test('invoice: set the reply address, e-mail the PDF after confirming, and see that it was sent', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await expect(page.getByRole('link', { name: 'Relaties' })).toBeVisible();

  const api = async (method: string, path: string, data?: unknown) => {
    const { csrfToken } = await (await page.request.post('/api/v1/auth/login', { data: { email: 'eigenaar@voorbeeld.test', password: 'demo-wachtwoord-2026' } })).json();
    const { workspaces } = await (await page.request.get('/api/v1/me')).json();
    const r = await page.request.fetch(`/api/v1/workspaces/${workspaces[0].id}${path}`, { method, data, headers: { 'x-csrf-token': csrfToken, 'idempotency-key': `e2e-${crypto.randomUUID()}` } });
    expect(r.ok(), await r.text()).toBeTruthy();
    return r.json();
  };
  const day = new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Amsterdam' }).format(new Date());
  const customer = await api('POST', '/customers', { name: 'Mailklant B.V.', addressLine: 'Proefweg 1', postalCode: '2000 AA', city: 'Leiden', email: 'administratie@mailklant.test' });
  const invoice = await api('POST', '/sales-invoices', { customerId: customer.id, invoiceDate: day, supplyDate: day, lines: [{ description: 'Advies', quantity: '1', unitPrice: '100.00', vatCode: 'NL_HIGH_21' }] });
  const { number } = await api('POST', `/sales-invoices/${invoice.id}/issue`, {});
  await page.reload(); // the page takes the new session's CSRF token

  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  await page.getByLabel('Antwoordadres voor klanten').fill('zzp@voorbeeld.test');
  await page.getByRole('button', { name: 'Antwoordadres opslaan' }).click();
  await expect(page.getByRole('status')).toContainText('Antwoorden van klanten gaan naar zzp@voorbeeld.test.');

  await page.getByRole('link', { name: 'Facturen' }).click();
  await page.getByRole('link', { name: number }).click();
  await page.getByRole('button', { name: 'E-mailen naar klant' }).click();
  await expect(page.getByTestId('mail-confirm')).toContainText('administratie@mailklant.test');
  expect(mailTo('administratie@mailklant.test')).toHaveLength(0); // nothing goes out before the confirmation
  await page.screenshot({ path: 'test-results/factuur-mailen.png', fullPage: true });
  await page.getByRole('button', { name: 'Nu versturen' }).click();
  await expect(page.getByTestId('invoice-emails')).toContainText('administratie@mailklant.test: verstuurd op', { timeout: 20_000 });
  await page.screenshot({ path: 'test-results/factuur-verstuurd.png', fullPage: true });

  const mails = mailTo('administratie@mailklant.test');
  expect(mails).toHaveLength(1);
  expect(mails[0]).toContain('Reply-To: zzp@voorbeeld.test');
  expect(mails[0]).toContain(`${number}.pdf`);
  await api('POST', `/sales-invoices/${invoice.id}/credit`, { date: day, reason: 'Testfactuur' });
});
