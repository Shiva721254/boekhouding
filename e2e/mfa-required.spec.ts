import { expect, test } from '@playwright/test';
import { fromBase32, totp } from './totp';
import { readQr } from './qr';

// Two-step login required for everyone (D-SEC-1), against the second e2e server (port 5198, own seeded database).
test.use({ baseURL: 'http://127.0.0.1:5198' });

test('mandatory two-step login: first login forces set-up, then the normal two-step login applies', async ({ page }) => {
  const login = async () => {
    await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
    await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
    await page.getByRole('button', { name: 'Inloggen' }).click();
  };
  await page.goto('/');
  await login();

  // First login: only the set-up screen, no menu.
  const enroll = page.getByTestId('mfa-enroll');
  await expect(enroll.getByRole('heading', { name: 'Inloggen in twee stappen instellen' })).toBeVisible();
  await expect(enroll).toContainText('verplicht voor iedereen');
  await expect(page.getByRole('navigation', { name: 'Hoofdmenu' })).toHaveCount(0);
  // A reload does not get around it.
  await page.reload();
  await expect(page.getByTestId('mfa-enroll')).toBeVisible();

  const secretText = (await page.getByTestId('mfa-secret').textContent())!;
  const secret = fromBase32(secretText);
  // The QR code, read back as a phone camera would, is exactly the link with this secret.
  const uri = await readQr(page.getByTestId('mfa-qr'));
  expect(uri).toBe(await page.getByRole('link', { name: 'Openen in authenticator-app' }).getAttribute('href'));
  expect(new URL(uri!).searchParams.get('secret')).toBe(secretText.replaceAll(' ', ''));
  await page.getByLabel('Code uit de app').fill(totp(secret));
  await page.getByRole('button', { name: 'Inschakelen' }).click();
  await expect(page.getByTestId('recovery-codes').locator('code')).toHaveCount(10);
  const continueBtn = page.getByRole('button', { name: 'Doorgaan naar de administratie' });
  await expect(continueBtn).toBeDisabled();
  await page.getByLabel('Ik heb mijn herstelcodes bewaard').check();
  await page.getByTestId('mfa-enroll').screenshot({ path: 'docs/evidence/12-verplicht-tweestaps.png', mask: [page.getByTestId('recovery-codes').locator('ul')] });
  await continueBtn.click();
  await expect(page.getByRole('navigation', { name: 'Hoofdmenu' })).toBeVisible();

  // It cannot be switched off, only set up again for a new phone.
  await page.getByRole('link', { name: 'Beveiliging' }).click();
  await expect(page.getByTestId('mfa-required')).toContainText('verplicht voor iedereen en kan niet uit');
  await expect(page.getByRole('button', { name: 'Uitschakelen' })).toHaveCount(0);
  await expect(page.getByRole('heading', { name: 'Opnieuw instellen (nieuwe telefoon)' })).toBeVisible();

  // Next login: password, then a code.
  await page.getByRole('button', { name: 'Uitloggen' }).click();
  await login();
  await expect(page.getByRole('heading', { name: 'Inloggen: stap 2' })).toBeVisible();
  await page.getByLabel('Code uit je authenticator-app').fill(totp(secret, 1)); // the enable code's step is used up
  await page.getByRole('button', { name: 'Bevestigen' }).click();
  await expect(page.getByRole('navigation', { name: 'Hoofdmenu' })).toBeVisible();
});
