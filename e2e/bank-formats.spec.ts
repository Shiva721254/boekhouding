import { test, expect } from '@playwright/test';
import { join } from 'node:path';

// Importing a statement here would add bank items to the shared demo workspace that the slice test counts on,
// so this checks detection and the wrong-account guard only. Posting camt.053 and MT940 files is covered in BankFormatTests (xUnit).
test('an MT940 statement is recognised and refused for another account', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('E-mailadres').fill('eigenaar@voorbeeld.test');
  await page.getByLabel('Wachtwoord', { exact: true }).fill('demo-wachtwoord-2026');
  await page.getByRole('button', { name: 'Inloggen' }).click();
  await page.getByRole('link', { name: 'Bank', exact: true }).click();

  await page.getByLabel('Afschrift (CAMT.053, MT940 of CSV)').setInputFiles(join(process.cwd(), 'tests', 'fixtures', 'bank', 'mt940-ing.sta'));
  await expect(page.getByRole('heading', { name: /Voorbeeld: mt940-ing\.sta/ })).toContainText('MT940');
  await expect(page.getByRole('alert')).toContainText('Dit afschrift hoort bij rekening NL00TEST0000000001, niet bij NL00TEST0123456789.');
  await expect(page.getByRole('button', { name: /regel\(s\) verwerken/ })).toHaveCount(0);
});
