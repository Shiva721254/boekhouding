import { test, expect } from '@playwright/test';

// Invitation-only accounts: the owner invites a bookkeeper, who opens the one-time link and gets in with that role.
test('invitation: owner invites a bookkeeper, the link creates the account once', async ({ page, browser }) => {
  await page.goto('/');
  await expect(page.getByRole('button', { name: 'Nieuw account' })).toHaveCount(0);
  await expect(page.getByText('Je krijgt toegang via een uitnodiging')).toBeVisible();
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord').fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();

  await page.getByLabel('E-mailadres').fill('uitgenodigd@voorbeeld.test');
  await page.getByLabel('Rol').selectOption('bookkeeper');
  await page.getByRole('button', { name: 'Uitnodigen' }).click();
  const link = await page.getByLabel('Uitnodigingslink (eenmalig, 7 dagen geldig)').inputValue();
  expect(link).toContain('/#uitnodiging/');
  await expect(page.getByRole('table', { name: 'Openstaande uitnodigingen' })).toContainText('uitgenodigd@voorbeeld.test');
  await page.getByRole('heading', { name: 'Iemand uitnodigen' }).scrollIntoViewIfNeeded();
  await page.screenshot({ path: 'docs/evidence/13-uitnodiging.png', fullPage: false });

  // Opened by someone who is still logged in: the app explains it instead of showing the books, and staying logged in is possible.
  await page.goto(link);
  await expect(page.getByTestId('link-logged-in')).toContainText('maak je een nieuw account');
  await page.getByRole('button', { name: 'Ingelogd blijven' }).click();
  await expect(page.getByRole('heading', { name: 'Overzicht' })).toBeVisible();
  await expect(page).not.toHaveURL(/uitnodiging/);

  const guest = await browser.newPage();
  await guest.goto(link);
  await expect(guest.getByRole('heading', { name: 'Uitnodiging accepteren' })).toBeVisible();
  await expect(guest.getByTestId('invite-info')).toContainText('boekhouder');
  await expect(guest.getByLabel('E-mailadres')).toHaveValue('uitgenodigd@voorbeeld.test');
  await guest.getByLabel('Wachtwoord').fill('nieuw-wachtwoord-2026');
  await guest.getByLabel('Je naam').fill('Noor Bakker');
  await guest.getByRole('button', { name: 'Account aanmaken en inloggen' }).click();
  await expect(guest.getByRole('navigation', { name: 'Hoofdmenu' })).toBeVisible();
  await expect(guest.getByText('Noor Bakker (bookkeeper)')).toBeVisible();

  // The same link does not work a second time.
  const again = await browser.newPage();
  await again.goto(link);
  await expect(again.getByRole('alert')).toContainText('al gebruikt');
  await again.getByRole('button', { name: 'Terug naar inloggen' }).click();
  await expect(again.getByRole('heading', { name: 'Inloggen', exact: true })).toBeVisible();
});
