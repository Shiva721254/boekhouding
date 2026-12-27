import { expect, test } from '@playwright/test';

test('recurring invoice: repeat an issued invoice, get a draft today, pause, resume and stop', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Facturen', exact: true }).click();
  await page.getByRole('button', { name: 'Nieuwe factuur' }).click();
  await page.getByLabel('Klant').selectOption({ label: 'Klant Testbedrijf B.V.' });
  await page.getByLabel('Omschrijving').fill('Onderhoud website');
  await page.getByLabel('Aantal').fill('1');
  await page.getByLabel('Prijs per stuk (excl. btw)').fill('77,00');
  await page.getByRole('button', { name: 'Concept opslaan' }).click();
  await expect(page.getByTestId('invoice-status')).toHaveText('concept');
  await expect(page.getByRole('button', { name: 'Herhalen' })).toHaveCount(0); // a draft can still change
  await page.getByRole('button', { name: 'Factuur uitreiken' }).click();
  await expect(page.getByRole('status')).toContainText('is uitgereikt en geboekt.');

  await page.getByRole('button', { name: 'Herhalen' }).click();
  // By default the first draft comes after this period, which is already invoiced.
  const today = new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Amsterdam' }).format(new Date());
  const start = page.getByLabel('Eerste concept op');
  const monthly = await start.inputValue();
  expect(monthly > today).toBe(true);
  await page.getByLabel('Hoe vaak').selectOption({ label: 'Elk jaar' });
  await expect(start).toHaveValue(new RegExp(`^${Number(today.slice(0, 4)) + 1}-${today.slice(5, 7)}`));
  await page.getByLabel('Hoe vaak').selectOption({ label: 'Elke maand' });
  await expect(start).toHaveValue(monthly);
  await start.fill(today);
  await page.getByRole('button', { name: 'Herhaling starten' }).click();
  await expect(page.getByRole('status')).toContainText('Het eerste concept staat al bij Facturen.');

  await page.getByRole('link', { name: 'Facturen', exact: true }).click();
  const list = page.getByTestId('recurring-list');
  await expect(list).toContainText('elke maand');
  await expect(list).toContainText('€ 93,17');
  await page.getByLabel('Zoeken').fill('93,17');
  await page.getByLabel('Status').selectOption('concept');
  await expect(page.getByTestId('filter-count')).toContainText('1 van');
  await page.screenshot({ path: '/tmp/recurring.png', fullPage: true });
  await page.getByRole('button', { name: 'Filter wissen' }).click();

  await list.getByRole('button', { name: 'Pauzeren' }).click();
  await expect(list).toContainText('gepauzeerd');
  await list.getByRole('button', { name: 'Hervatten' }).click();
  await expect(list).toContainText('actief');
  await list.getByRole('button', { name: 'Stoppen' }).click();
  await expect(list).toHaveCount(0);
});
