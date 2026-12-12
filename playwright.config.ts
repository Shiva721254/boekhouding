import { defineConfig } from '@playwright/test';

export default defineConfig({
  testDir: 'e2e',
  timeout: 60_000,
  workers: 1,
  reporter: [['list'], ['html', { open: 'never' }]],
  use: { baseURL: 'http://127.0.0.1:5199', channel: process.env.PW_CHANNEL ?? 'chrome', locale: 'nl-NL', timezoneId: 'Europe/Amsterdam', trace: 'retain-on-failure', screenshot: 'only-on-failure' },
  webServer: [
    { command: 'npm run build:web && ./scripts/e2e-server.sh', url: 'http://127.0.0.1:5199/api/v1/health', timeout: 240_000, reuseExistingServer: false },
    // Two-step login required (D-SEC-1), own database; used by e2e/mfa-required.spec.ts.
    { command: './scripts/e2e-server.sh', env: { E2E_PORT: '5198', E2E_DB: 'boekhouding_e2e_mfa', E2E_MFA_REQUIRED: 'true', E2E_SKIP_BUILD: '1' }, url: 'http://127.0.0.1:5198/api/v1/health', timeout: 240_000, reuseExistingServer: false },
  ],
});
