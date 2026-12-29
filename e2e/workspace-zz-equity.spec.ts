import { expect, test } from '@playwright/test';

// Runs late: it books in last year, which the year-end test expects to be empty.
test('year result: close last year and move the result to equity', async ({ page }) => {
  const prev = Number(new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Amsterdam', year: 'numeric' }).format(new Date())) - 1;
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  const card = page.getByTestId('year-end');
  const yearSelect = card.getByLabel('Boekjaar', { exact: true });
  await expect(yearSelect).not.toHaveValue('');
  if (!(await yearSelect.locator(`option[value="${prev}"]`).count())) {
    await card.getByLabel('Nieuw boekjaar').fill(String(prev));
    await card.getByRole('button', { name: 'Boekjaar toevoegen' }).click();
    await expect(page.getByRole('status')).toContainText(`Boekjaar ${prev} is aangemaakt`);
  }

  await page.getByRole('link', { name: 'Inkoop' }).click();
  await page.getByLabel('Of nieuwe leverancier').fill('Leverancier vorig jaar');
  await page.getByRole('button', { name: 'Toevoegen', exact: true }).click();
  await expect(page.getByLabel('Leverancier', { exact: true })).not.toHaveValue('');
  await page.getByLabel('Factuurnummer leverancier').fill('VJ-1');
  await page.getByLabel('Factuurdatum').fill(`${prev}-05-01`);
  await page.getByLabel('Vervaldatum').fill(`${prev}-05-15`);
  await page.getByLabel('Omschrijving').fill('Kosten vorig jaar');
  await page.getByLabel('Bedrag excl. btw').fill('100,00');
  await page.getByRole('button', { name: 'Boeken', exact: true }).click();
  await expect(page.getByRole('status')).toContainText('Inkoopfactuur geboekt');

  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  await yearSelect.selectOption(String(prev));
  await card.getByRole('button', { name: `Boekjaar ${prev} afsluiten` }).click();
  await expect(card.getByTestId('year-equity')).toContainText('eenmanszaak');
  await card.screenshot({ path: '/tmp/equity.png' });
  await card.getByRole('button', { name: 'Naar eigen vermogen boeken' }).click();
  await expect(page.getByRole('status')).toContainText('0500 Eigen vermogen');
  await expect(card.getByTestId('year-equity')).toHaveCount(0);
  await expect(card).toContainText('staan op 0500 Eigen vermogen');

  // The figures for the income tax return: only costs of 100,00, nothing taken out or put in.
  await page.getByRole('link', { name: 'Rapporten' }).click();
  await page.getByLabel('Van', { exact: true }).fill(`${prev}-01-01`);
  await page.getByLabel('Tot en met').fill(`${prev}-12-31`);
  await page.getByRole('tab', { name: 'Privé en vermogen' }).click();
  await expect(page.getByTestId('equity')).toContainText('−€ 100,00');
  await expect(page.getByRole('tabpanel')).toContainText('Sluit aan');
  await expect(page.getByText(/^Bron: geboekt grootboek, t\/m boeking \d+\.$/)).toBeVisible();
  await page.screenshot({ path: '/tmp/equity-report.png' });
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  await yearSelect.selectOption(String(prev));

  await card.getByLabel('Reden voor heropenen').fill('Correctie test');
  await card.getByRole('button', { name: 'Boekjaar heropenen' }).click();
  await expect(page.getByRole('status')).toContainText(`Boekjaar ${prev} is heropend`);
});
