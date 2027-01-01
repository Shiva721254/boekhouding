import { expect, type Page } from '@playwright/test';

/** A year far enough back that every date in it has passed, and apart from this year and last year, which other tests use. */
export const PAST = 2023;

/** The demo workspace starts with the current year only; adds the past year when it is not there yet. */
export async function addPastYear(page: Page) {
  await page.getByRole('link', { name: 'Periodes en logboek' }).click();
  const card = page.getByTestId('year-end');
  await card.getByLabel('Nieuw boekjaar').fill(String(PAST));
  await card.getByRole('button', { name: 'Boekjaar toevoegen' }).click();
  await expect(page.getByText(new RegExp(`Boekjaar ${PAST} (is aangemaakt|bestaat al)`))).toBeVisible();
}
