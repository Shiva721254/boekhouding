import { test, expect } from '@playwright/test';
import { readdirSync, readFileSync, existsSync } from 'node:fs';
import { join } from 'node:path';

const mailDir = join(process.cwd(), 'test-results', 'mail-5199');

async function newestLink(): Promise<string> {
  for (let i = 0; i < 50; i++) {
    const files = existsSync(mailDir) ? readdirSync(mailDir).filter((f) => f.endsWith('.eml')).sort() : [];
    if (files.length) {
      // Quoted-printable may wrap long lines with '=' at the end; join them before searching.
      const text = readFileSync(join(mailDir, files.at(-1)!), 'utf8').replace(/=\r?\n/g, '');
      const m = text.match(/(https?:\/\/\S+#wachtwoord-herstellen\/[A-Za-z0-9_-]+)/);
      if (m) return m[1];
    }
    await new Promise((r) => setTimeout(r, 100));
  }
  throw new Error('no reset e-mail found in ' + mailDir);
}

// A user of its own, so the other browser tests can keep logging in with the demo passwords.
async function createUser(request: import('@playwright/test').APIRequestContext, email: string) {
  const login = await (await request.post('/api/v1/auth/login', { data: { email: 'eigenaar@voorbeeld.test', password: 'demo-wachtwoord-2026' } })).json();
  const me = await (await request.get('/api/v1/me')).json();
  const inv = await (await request.post(`/api/v1/workspaces/${me.workspaces[0].id}/invitations`, {
    data: { email, role: 'viewer' }, headers: { 'x-csrf-token': login.csrfToken } })).json();
  const token = inv.path.split('#uitnodiging/')[1];
  expect((await request.post('/api/v1/invitations/accept', { data: { token, displayName: 'Reset Test', password: 'oud-wachtwoord-2026' } })).status()).toBe(201);
}

test('forgot password: the e-mail link sets a new password once', async ({ page, playwright }) => {
  const api = await playwright.request.newContext({ baseURL: 'http://127.0.0.1:5199' });
  await createUser(api, 'herstel@voorbeeld.test');
  await api.dispose();
  await page.goto('/');
  await page.getByRole('button', { name: 'Wachtwoord vergeten?' }).click();
  await page.getByLabel('E-mailadres').fill('herstel@voorbeeld.test');
  await page.getByRole('button', { name: 'Link versturen' }).click();
  await expect(page.getByRole('status')).toContainText('Als dit e-mailadres bij ons bekend is');

  const link = await newestLink();
  // Still logged in on this device: log out first, then the same link continues.
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('herstel@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('oud-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await expect(page.getByRole('navigation', { name: 'Hoofdmenu' })).toBeVisible();
  await page.goto(link);
  await expect(page.getByRole('heading', { name: 'Je bent al ingelogd' })).toBeVisible();
  await page.getByRole('button', { name: 'Uitloggen en doorgaan' }).click();
  await expect(page.getByRole('heading', { name: 'Nieuw wachtwoord kiezen' })).toBeVisible();
  await expect(page).not.toHaveURL(/wachtwoord-herstellen/);
  await page.getByLabel('Nieuw wachtwoord', { exact: true }).fill('nieuw-wachtwoord-2026');
  await page.getByLabel('Nieuw wachtwoord (nog een keer)').fill('nieuw-wachtwoord-2026');
  await page.getByRole('button', { name: 'Wachtwoord opslaan' }).click();
  await expect(page.getByRole('status')).toContainText('Je wachtwoord is gewijzigd');

  await page.getByLabel('E-mailadres').fill('herstel@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('nieuw-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await expect(page.getByRole('navigation', { name: 'Hoofdmenu' })).toBeVisible();

  // The link works only once.
  await page.getByRole('button', { name: 'Uitloggen' }).click();
  await page.goto(link);
  await page.getByLabel('Nieuw wachtwoord', { exact: true }).fill('nog-een-wachtwoord-1');
  await page.getByLabel('Nieuw wachtwoord (nog een keer)').fill('nog-een-wachtwoord-1');
  await page.getByRole('button', { name: 'Wachtwoord opslaan' }).click();
  await expect(page.getByRole('alert')).toContainText('werkt niet meer');
});
