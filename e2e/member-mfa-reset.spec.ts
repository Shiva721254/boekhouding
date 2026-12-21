import { test, expect } from '@playwright/test';
import { fromBase32, totp } from './totp';

// A member of the demo workspace only, with two-step login on (set up through the API, as the phone would).
async function memberWithMfa(playwright: import('@playwright/test').PlaywrightWorkerArgs['playwright'], email: string) {
  const owner = await playwright.request.newContext({ baseURL: 'http://127.0.0.1:5199' });
  const login = await (await owner.post('/api/v1/auth/login', { data: { email: 'eigenaar@voorbeeld.test', password: 'demo-wachtwoord-2026' } })).json();
  const me = await (await owner.get('/api/v1/me')).json();
  const inv = await (await owner.post(`/api/v1/workspaces/${me.workspaces[0].id}/invitations`, {
    data: { email, role: 'viewer' }, headers: { 'x-csrf-token': login.csrfToken } })).json();
  const token = inv.path.split('#uitnodiging/')[1];
  expect((await owner.post('/api/v1/invitations/accept', { data: { token, displayName: 'Meekijker Telefoon Kwijt', password: 'meekijk-wachtwoord-2026' } })).status()).toBe(201);
  await owner.dispose();

  const m = await playwright.request.newContext({ baseURL: 'http://127.0.0.1:5199' });
  const ml = await (await m.post('/api/v1/auth/login', { data: { email, password: 'meekijk-wachtwoord-2026' } })).json();
  const setup = await (await m.post('/api/v1/auth/mfa/setup', { headers: { 'x-csrf-token': ml.csrfToken } })).json();
  expect((await m.post('/api/v1/auth/mfa/enable', { data: { code: totp(fromBase32(setup.secret)) }, headers: { 'x-csrf-token': ml.csrfToken } })).status()).toBe(200);
  await m.dispose();
}

test('owner resets the two-step login of a member who lost their phone', async ({ page, playwright }) => {
  await memberWithMfa(playwright, 'telefoon-kwijt@voorbeeld.test');

  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();

  const row = page.getByRole('row').filter({ hasText: 'telefoon-kwijt@voorbeeld.test' });
  await expect(row).toContainText('twee stappen aan');
  await row.getByRole('button', { name: 'Twee stappen resetten' }).click();
  const form = page.getByTestId('mfa-reset');
  await form.getByLabel('Reden').fill('Telefoon en herstelcodes kwijt, telefonisch gecontroleerd');
  await form.getByRole('button', { name: 'Resetten' }).click();
  await expect(page.getByRole('status')).toContainText('is gereset');
  await expect(row).toContainText('twee stappen uit');
  await expect(row.getByRole('button', { name: 'Twee stappen resetten' })).toHaveCount(0);
});
