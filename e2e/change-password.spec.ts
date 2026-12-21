import { test, expect } from '@playwright/test';

// A user of its own, so the other browser tests can keep logging in with the demo passwords.
async function createUser(request: import('@playwright/test').APIRequestContext, email: string) {
  const login = await (await request.post('/api/v1/auth/login', { data: { email: 'eigenaar@voorbeeld.test', password: 'demo-wachtwoord-2026' } })).json();
  const me = await (await request.get('/api/v1/me')).json();
  const inv = await (await request.post(`/api/v1/workspaces/${me.workspaces[0].id}/invitations`, {
    data: { email, role: 'viewer' }, headers: { 'x-csrf-token': login.csrfToken } })).json();
  const token = inv.path.split('#uitnodiging/')[1];
  expect((await request.post('/api/v1/invitations/accept', { data: { token, displayName: 'Wijzig Test', password: 'oud-wachtwoord-2026' } })).status()).toBe(201);
}

test('change password while logged in: the new password works, the old one no longer does', async ({ page, playwright }) => {
  const api = await playwright.request.newContext({ baseURL: 'http://127.0.0.1:5199' });
  await createUser(api, 'wijzig@voorbeeld.test');
  await api.dispose();

  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('wijzig@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('oud-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Beveiliging' }).click();

  const form = page.getByTestId('change-password');
  await form.getByLabel('Huidig wachtwoord').fill('niet-het-goede-1');
  await form.getByLabel('Nieuw wachtwoord', { exact: true }).fill('nieuw-wachtwoord-2026');
  await form.getByLabel('Nieuw wachtwoord (nog een keer)').fill('nieuw-wachtwoord-2026');
  await form.getByRole('button', { name: 'Wachtwoord wijzigen' }).click();
  await expect(page.getByRole('status')).toContainText('Je huidige wachtwoord klopt niet');

  await form.getByLabel('Huidig wachtwoord').fill('oud-wachtwoord-2026');
  await form.getByRole('button', { name: 'Wachtwoord wijzigen' }).click();
  await expect(page.getByRole('status')).toContainText('Je wachtwoord is gewijzigd');

  await page.getByRole('button', { name: 'Uitloggen' }).click();
  await page.getByLabel('E-mailadres').fill('wijzig@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('oud-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await expect(page.getByRole('alert')).toBeVisible();
  await page.getByLabel('Wachtwoord', { exact: true }).fill('nieuw-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await expect(page.getByRole('navigation', { name: 'Hoofdmenu' })).toBeVisible();
});
